using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Tools;
using Microsoft.Data.Sqlite;

namespace Hermes.Backup;

public static partial class ProfileBackup
{
    private const string DraftEntry = "local-drafts.json";
    private const int DraftLimit = 512;

    // Local text lives in sessions or draft.md. The portable representation
    // deliberately has no scope, workspace, remote room or second text field.
    private sealed record LocalDraft(string Kind, string Id, ChatAttachment[] Files, bool Unconfirmed);

    private static SavedInput[]? SnapshotPending(IReadOnlyList<SavedInput>? pending, CancellationToken token)
    {
        if (pending == null) return null;
        if (pending.Count > DraftLimit) throw new InvalidDataException("Too many local drafts to back up.");
        var copy = new SavedInput[pending.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var input = pending[i];
            if (input?.Files is not { Length: > 0 and <= Attachments.Limit })
                throw new InvalidDataException("Choose one to five attachments per local draft.");
            copy[i] = input with { Files = input.Files.ToArray(), Workspace = null };
        }
        return copy;
    }

    private static byte[]? LocalDrafts(FileAccessPolicy source, FileAccessPolicy target, IReadOnlyList<SavedInput>? pending,
        bool restoring, BackupContents data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<SavedInput> saved;
        try
        {
            if (restoring)
            {
                if (!File.Exists(source.Resolve(DraftEntry))) return null;
                saved = ReadDrafts(source.ReadBytes(DraftEntry, (int)LimitFor(DraftEntry)), token);
            }
            else
            {
                foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                {
                    string path = source.Resolve("desktop-drafts.db" + suffix);
                    if (File.Exists(path) && !FileAccessPolicy.IsRegular(path))
                        throw new IOException("The draft store and sidecars must be regular files without links.");
                }
                saved = SavedInputs.Local(source.Root);
            }
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or FormatException or InvalidCastException)
        {
            throw new InvalidDataException("Cannot read the selected local draft attachments.");
        }
        if (saved.Count == 0 && pending is not { Count: > 0 }) return null;
        if (saved.Count + (pending?.Count ?? 0) > DraftLimit)
            throw new InvalidDataException("Too many local drafts to back up.");

        // Test membership against the actual profile-filtered snapshot, never
        // against another writer's potentially newer view of the source.
        string sessions = target.Resolve("conversations.db");
        using var db = File.Exists(sessions) ? Open(sessions, true) : null;
        using var check = db?.CreateCommand();
        if (check != null)
        {
            check.CommandText = "SELECT 1 FROM sessions WHERE id=$id";
            check.Parameters.Add("$id", SqliteType.Text);
        }

        long remaining = LimitFor(DraftEntry);
        int omitted = 0;
        var drafts = new SortedDictionary<string, LocalDraft>(StringComparer.Ordinal);
        foreach (var input in saved) Include(input, fromDisk: !restoring);
        if (pending != null)
            foreach (var input in pending) Include(input, fromDisk: false);
        if (omitted > 0)
            data.Warnings.Add($"Omitted {omitted} saved drafts without a matching conversation in this profile.");
        if (drafts.Count == 0) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(drafts.Values, ManifestJson);
        if (bytes.Length > LimitFor(DraftEntry))
            throw new InvalidDataException("Local draft attachments exceed 64 MiB.");
        if (restoring)
            SavedInputs.Save(target.Root, "local", drafts.Values.Select(row =>
                new SavedInput(row.Kind, row.Id, "", row.Files, row.Unconfirmed)));
        return bytes;

        void Include(SavedInput input, bool fromDisk)
        {
            token.ThrowIfCancellationRequested();
            if (input.Text != "" || input.Files is not { Length: > 0 and <= Attachments.Limit } ||
                input.Kind is not ("new" or "chat") || input.Kind == "new" && input.Id != "" ||
                input.Kind == "chat" && !Guid.TryParseExact(input.Id, "N", out _))
                throw new InvalidDataException("Invalid local draft binding.");
            if (input.Kind == "chat")
            {
                if (check != null) check.Parameters["$id"].Value = input.Id;
                if (check?.ExecuteScalar() == null)
                {
                    if (!fromDisk) throw new InvalidDataException("A draft has no matching local conversation.");
                    omitted++;
                    return;
                }
            }

            var safe = input with { Workspace = null };
            try { SavedInputs.Validate(safe); }
            catch (FormatException) { throw new InvalidDataException("A draft has invalid attachment data."); }
            long minimum = 0;
            Span<byte> header = stackalloc byte[12];
            foreach (var file in safe.Files)
            {
                if (file.Name is "." or ".." || file.Name.IndexOfAny(['/', '\\']) >= 0 || file.Name.Any(FileAccessPolicy.UnsafeControl))
                    throw new InvalidDataException("A local draft contains an invalid attachment name.");
                var prefix = file.DataBase64.AsSpan(0, Math.Min(file.DataBase64.Length, 16));
                if (file.DataBase64.AsSpan().IndexOfAny(" \t\r\n") >= 0 ||
                    !Convert.TryFromBase64Chars(prefix, header, out int decoded) ||
                    Attachments.MediaType(header[..decoded]) != file.MediaType)
                    throw new InvalidDataException("A draft has invalid attachment data.");
                minimum += file.DataBase64.Length + file.DataBase64.AsSpan().Count('+') * 5L;
                if (minimum > remaining) throw new InvalidDataException("Local draft attachments exceed 64 MiB.");
                if (file.MediaType == "text/plain")
                {
                    byte[] text = Convert.FromBase64String(file.DataBase64);
                    if (text.Contains((byte)0)) throw new InvalidDataException("Draft text attachments cannot contain NUL.");
                    try { new UTF8Encoding(false, true).GetCharCount(text); }
                    catch (DecoderFallbackException) { throw new InvalidDataException("Draft text attachments require UTF-8."); }
                }
            }
            // Also ensure that the restored records fit the desktop store's
            // aggregate read limit, including its envelope for each draft.
            if ((remaining -= JsonSerializer.SerializeToUtf8Bytes(safe).Length) < 0)
                throw new InvalidDataException("Local draft attachments exceed 64 MiB.");
            if (!drafts.TryAdd(safe.Id, new(safe.Kind, safe.Id, safe.Files, safe.Unconfirmed)))
                throw new InvalidDataException("Two local drafts belong to the same chat. Review the open windows first.");
            data.LocalAttachments += safe.Files.Length;
        }
    }

    private static List<SavedInput> ReadDrafts(byte[] payload, CancellationToken token)
    {
        var reader = new Utf8JsonReader(payload, new JsonReaderOptions { MaxDepth = 8 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw new JsonException();
        var rows = new List<SavedInput>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            token.ThrowIfCancellationRequested();
            if (reader.TokenType != JsonTokenType.StartObject || rows.Count >= DraftLimit) throw new JsonException();
            // Check the array bound before materializing any file objects.
            var scan = reader;
            int count = 0;
            while (scan.Read() && scan.CurrentDepth > 1)
                if (scan.CurrentDepth == 3 && scan.TokenType != JsonTokenType.EndObject &&
                    (scan.TokenType != JsonTokenType.StartObject || ++count > Attachments.Limit))
                    throw new JsonException();
            var row = JsonSerializer.Deserialize<LocalDraft>(ref reader, ManifestJson) ?? throw new JsonException();
            rows.Add(new(row.Kind, row.Id, "", row.Files, row.Unconfirmed));
        }
        if (rows.Count == 0 || reader.TokenType != JsonTokenType.EndArray || reader.Read()) throw new JsonException();
        return rows;
    }
}
