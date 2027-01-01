using System.Text;
using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record QueuedInput(string Id, string Text, IReadOnlyList<string> FileNames);
public sealed record QueueClaim(string InputId, string? Model, string? Workspace);

public sealed partial class SessionStore
{
    private const int QueueLimit = 12;
    private const int QueueBytes = 64 * 1024 * 1024;

    private static void CheckInput(string text, int fileCount)
    {
        if (fileCount == 0 && string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Enter a message or attach a file.");
        if (text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > 128 * 1024)
            throw new ArgumentException("Choose up to 128 KiB of text without NUL characters.");
    }

    /// <summary>Save the payload before clearing the corresponding draft. Items have no permission to run on their own.</summary>
    public QueuedInput EnqueueInput(string sessionId, string text, IReadOnlyList<ChatAttachment> files, string? expectedDraft = null)
    {
        CheckInput(text, files.Count);
        if (files.Count > 5 || files.Any(file => file.Name.Length > 1024 || file.MediaType.Length > 128 ||
            file.DataBase64.Length > 6_990_508))
            throw new ArgumentException("Queue at most five attachments of 5 MiB each.");
        var payload = JsonSerializer.Serialize(files);
        var item = new QueuedInput(Guid.NewGuid().ToString("N"), text, files.Select(file => file.Name).ToArray());
        var bytes = Encoding.UTF8.GetByteCount(payload);
        return Write(tx =>
        {
            var session = Require(tx, sessionId);
            if (session.ApiManaged) throw new InvalidOperationException("Branch this shared API chat before queuing private messages.");
            if (session.Archived) throw new InvalidOperationException("Restore this archived chat before adding messages.");
            if (expectedDraft != null && session.Draft != expectedDraft)
                throw new InvalidOperationException("This draft changed in another window. Reopen the conversation first.");
            using (var usage = Command(tx, """
                SELECT COUNT(*), COALESCE(SUM(octet_length(attachments)),0) FROM queued_inputs WHERE session_id=$id
                """, ("id", sessionId)))
            using (var row = usage.ExecuteReader())
            {
                if (!row.Read() || row.GetInt32(0) >= QueueLimit || row.GetInt64(1) + bytes > QueueBytes)
                    throw new InvalidOperationException("This queue is full. Send or remove an earlier item first.");
            }
            using var insert = Command(tx, """
                INSERT INTO queued_inputs(id, session_id, content, names, attachments) VALUES($input, $session, $text, $names, $files)
                """, ("input", item.Id), ("session", sessionId), ("text", text),
                ("names", JsonSerializer.Serialize(item.FileNames)), ("files", payload));
            insert.ExecuteNonQuery();
            if (expectedDraft != null)
            {
                using var clear = Command(tx, "UPDATE sessions SET draft='' WHERE id=$id", ("id", sessionId));
                clear.ExecuteNonQuery();
            }
            return item;
        });
    }

    public IReadOnlyList<QueuedInput> QueuedInputs(string sessionId) => Read(tx =>
    {
        Require(tx, sessionId);
        using var select = Command(tx, """
            SELECT id, content, names FROM queued_inputs WHERE session_id=$session ORDER BY priority, seq
            """, ("session", sessionId));
        using var row = select.ExecuteReader();
        var result = new List<QueuedInput>();
        while (row.Read())
            result.Add(new(row.GetString(0), row.GetString(1), JsonSerializer.Deserialize<string[]>(row.GetString(2))!));
        return result;
    });

    public ChatMessage QueuedMessage(string sessionId, string inputId) => Read(tx =>
    {
        Require(tx, sessionId);
        using var select = Command(tx, """
            SELECT content, attachments FROM queued_inputs WHERE session_id=$session AND id=$input
            """, ("session", sessionId), ("input", inputId));
        using var row = select.ExecuteReader();
        if (!row.Read()) throw QueueChanged();
        return new ChatMessage("user", row.GetString(0), Attachments: JsonSerializer.Deserialize<ChatAttachment[]>(row.GetString(1)));
    });

    public string EditQueuedInput(string sessionId, string inputId, string text) => Write(tx =>
    {
        Require(tx, sessionId);
        using var count = Command(tx, "SELECT json_array_length(names) FROM queued_inputs WHERE session_id=$session AND id=$input",
            ("session", sessionId), ("input", inputId));
        if (count.ExecuteScalar() is not long fileCount) throw QueueChanged();
        CheckInput(text, (int)fileCount);
        // Any in-memory approval for the old content must cease to match.
        var next = Guid.NewGuid().ToString("N");
        using var update = Command(tx, "UPDATE queued_inputs SET content=$text, id=$next WHERE session_id=$session AND id=$input",
            ("session", sessionId), ("input", inputId), ("next", next), ("text", text));
        if (update.ExecuteNonQuery() != 1) throw QueueChanged();
        return next;
    });

    public void PrioritizeInput(string sessionId, string inputId) => Write(tx =>
    {
        Require(tx, sessionId);
        using var update = Command(tx, """
            UPDATE queued_inputs SET priority=(SELECT MIN(priority)-1 FROM queued_inputs WHERE session_id=$session)
            WHERE session_id=$session AND id=$input
            """, ("input", inputId), ("session", sessionId));
        if (update.ExecuteNonQuery() != 1) throw QueueChanged();
    });

    public void RemoveQueuedInput(string sessionId, string inputId) => Write(tx =>
    {
        Require(tx, sessionId);
        using var remove = Command(tx, "DELETE FROM queued_inputs WHERE session_id=$session AND id=$input",
            ("session", sessionId), ("input", inputId));
        if (remove.ExecuteNonQuery() != 1) throw QueueChanged();
    });

    private static InvalidOperationException QueueChanged() =>
        new("The queue changed. Review the remaining messages before continuing.");

    private void ConsumeQueuedInput(SqliteTransaction tx, string id, QueueClaim claim, IReadOnlyList<ChatMessage> messages)
    {
        var session = Require(tx, id);
        if (session.Archived || session.Model != claim.Model || session.Workspace != claim.Workspace ||
            messages.Count == 0 || messages[^1].Role != "user")
            throw QueueChanged();
        using var consume = Command(tx, """
            DELETE FROM queued_inputs
            WHERE session_id=$session AND id=$input AND content=$text AND attachments=$files
            AND seq=(SELECT seq FROM queued_inputs WHERE session_id=$session ORDER BY priority, seq LIMIT 1)
            """, ("session", id), ("input", claim.InputId), ("text", messages[^1].Content),
            ("files", JsonSerializer.Serialize(messages[^1].Attachments ?? [])));
        if (consume.ExecuteNonQuery() != 1) throw QueueChanged();
    }
}
