using System.Collections.Immutable;
using System.Text;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record PromptHistoryPage(IReadOnlyList<PromptPreview> Prompts, int Total, bool HasOlder);

internal sealed record PromptSnapshot(SessionStore Owner, string SessionId, string? Workspace, string? Model,
    SessionRoute? Route, long Tail, long Count, long Revision);

public sealed class PromptPreview
{
    internal PromptSnapshot Snapshot { get; }
    public int Number { get; }
    public long Sequence { get; }
    public string Snippet { get; }
    public bool HasAttachments { get; }
    public DateTimeOffset Timestamp { get; }

    internal PromptPreview(PromptSnapshot snapshot, int number, long sequence, string snippet, bool attachments,
        DateTimeOffset timestamp)
    {
        Snapshot = snapshot;
        Number = number;
        Sequence = sequence;
        Snippet = snippet;
        HasAttachments = attachments;
        Timestamp = timestamp;
    }
}

public sealed class PromptSelection
{
    internal PromptSnapshot Snapshot { get; }
    internal ChatMessage Original { get; }
    public string SessionId => Snapshot.SessionId;
    public int Number { get; }
    public int Total { get; }
    public int TurnsUndone => Total - Number + 1;
    public ChatMessage Message { get; }
    public bool IsMixture { get; }
    public string EditText => IsMixture ? "/moa -- " + Message.Content : Message.Content;

    internal PromptSelection(PromptSnapshot snapshot, int number, int total, ChatMessage original, string text, bool mixture = false)
    {
        Snapshot = snapshot;
        IsMixture = mixture;
        Number = number;
        Total = total;
        Original = original with
        {
            ToolCalls = original.ToolCalls?.ToImmutableArray(),
            Attachments = original.Attachments?.ToImmutableArray()
        };
        Message = Original with { Content = text };
    }
}

public sealed partial class SessionStore
{
    private static InvalidOperationException PromptChanged() =>
        new("The selected prompt or chat changed. Reopen prompt history before continuing.");

    private PromptSnapshot PromptState(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, """
            SELECT s.workspace, s.model, s.archived, EXISTS(SELECT 1 FROM api_managed WHERE session_id=$id),
                (SELECT count(*) FROM messages WHERE session_id=$id),
                COALESCE((SELECT revision FROM prompt_revisions WHERE session_id=$id),0)
            FROM sessions s WHERE s.id=$id AND s.profile=$profile
            """, ("id", id), ("profile", Profile));
        using var row = select.ExecuteReader();
        if (!row.Read()) throw Missing();
        if (row.GetBoolean(2) || row.GetBoolean(3))
            throw new InvalidOperationException("Choose an active private chat to rewind.");
        return new(this, id, Text(row, 0), Text(row, 1), Route(tx, id), AutomationTail(tx, id), row.GetInt64(4), row.GetInt64(5));
    }

    /// <summary>Newest first, numbered from one at the oldest human prompt. The cursor is an exclusive prompt ID.</summary>
    public PromptHistoryPage PromptHistory(string id, long beforeSequence = 0, int limit = 30, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(beforeSequence);
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        return ReadTranscript(token, tx =>
        {
            var state = PromptState(tx, id);
            var page = new List<PromptHead>(limit);
            int total = 0, skipped = 0;
            bool found = beforeSequence == 0;
            foreach (var prompt in PromptHeads(tx, id, descending: true, token))
            {
                total++;
                if (!found)
                {
                    if (prompt.Sequence == beforeSequence) found = true;
                    skipped++;
                }
                else if (page.Count < limit) page.Add(prompt with { Text = PromptSnippet(prompt.Text) });
            }
            if (!found) throw PromptChanged();
            var previews = page.Select((p, index) => new PromptPreview(state, total - skipped - index,
                p.Sequence, p.Text, p.Attachments, p.Time)).ToArray();
            return new PromptHistoryPage(Array.AsReadOnly(previews), total, total > skipped + page.Count);
        });
    }

    /// <summary>Positive numbers start at one. Negative numbers count from the newest and clamp at the oldest.</summary>
    public PromptSelection SelectPrompt(string id, int number, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(number);
        return ReadTranscript(token, tx => SelectPrompt(tx, id, number, 0, null, token));
    }

    public PromptSelection SelectPrompt(string id, PromptPreview preview, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        return ReadTranscript(token, tx => SelectPrompt(tx, id, preview.Number, preview.Sequence, preview, token));
    }

    public PromptSelection SelectPromptBySequence(string id, long sequence, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequence);
        return ReadTranscript(token, tx => SelectPrompt(tx, id, 0, sequence, null, token));
    }

    private PromptSelection SelectPrompt(SqliteTransaction tx, string id, int number, long sequence,
        PromptPreview? preview, CancellationToken token)
    {
        var state = PromptState(tx, id);
        if (preview != null && state != preview.Snapshot) throw PromptChanged();
        int total = 0, ordinal = 0;
        long target = 0;
        foreach (var prompt in PromptHeads(tx, id, descending: number < 0, token))
        {
            total++;
            if (sequence > 0 ? prompt.Sequence == sequence : number < 0 ? total <= -(long)number : total == number)
            {
                ordinal = total;
                target = prompt.Sequence;
            }
        }
        if (number < 0 && target != 0) ordinal = total - ordinal + 1;
        if (target == 0)
        {
            if (sequence != 0) throw PromptChanged();
            if (total == 0) throw new InvalidOperationException("There are no human prompts in this chat.");
            throw new ArgumentOutOfRangeException(nameof(number), $"Choose a prompt from 1 to {total}.");
        }
        var original = LoadPrompt(tx, id, target);
        bool files = original.Attachments is { Count: > 0 };
        bool mixture = IsMixturePrompt(tx, id, target);
        var text = mixture ? original.Content : HumanPrompt.Text(original.Content, files) ?? throw PromptChanged();
        if (preview != null && (ordinal != number || files != preview.HasAttachments ||
            original.Timestamp != preview.Timestamp || PromptSnippet(text) != preview.Snippet))
            throw PromptChanged();
        return new(state, ordinal, total, original, text, mixture);
    }

    private static ChatMessage LoadPrompt(SqliteTransaction tx, string id, long sequence)
    {
        using var select = Command(tx, $"""
            SELECT {TranscriptColumns} FROM messages m
            WHERE m.session_id=$id AND m.id=$sequence AND m.visible=1 AND m.role='user' AND m.summary_for IS NULL
            """, ("id", id), ("sequence", sequence));
        using var row = select.ExecuteReader();
        return row.Read() ? ReadStoredMessage(row).Message : throw PromptChanged();
    }

    /// <summary>Fork immediately before the reviewed question. No draft, authority or run state follows from the parent.</summary>
    public SessionInfo BranchBefore(PromptSelection selection, string? draft = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return Write(tx =>
        {
            string id = selection.SessionId;
            if (selection.Snapshot != PromptState(tx, id)) throw PromptChanged();
            var expected = selection.Original;
            if (IsMixturePrompt(tx, id, expected.Sequence) != selection.IsMixture) throw PromptChanged();
            if (selection.IsMixture && draft == expected.Content) draft = selection.EditText;
            var stored = LoadPrompt(tx, id, expected.Sequence);
            if (stored with { Attachments = expected.Attachments, ToolCalls = expected.ToolCalls } != expected ||
                !(stored.Attachments ?? []).SequenceEqual(expected.Attachments ?? []) ||
                !(stored.ToolCalls ?? []).SequenceEqual(expected.ToolCalls ?? [])) throw PromptChanged();
            CheckPromptBoundary(tx, id, expected.Sequence, activeOnly: false);
            var child = Fork(tx, id, expected.Sequence, before: true);
            // An empty unbound chat would otherwise be enrolled into the current endpoint on first send.
            if (child.MessageCount == 0 && selection.Snapshot.Route == null)
                Bind(tx, child.Id, new("unverified", "Unverified provider"));
            if (string.IsNullOrEmpty(draft)) return child;
            using var stage = Command(tx, "UPDATE sessions SET draft=$draft WHERE id=$id",
                ("id", child.Id), ("draft", draft));
            if (stage.ExecuteNonQuery() != 1) throw PromptChanged();
            return child with { Draft = draft };
        });
    }

    private readonly record struct PromptHead(long Sequence, DateTimeOffset Time, bool Attachments, string Text);

    // Counting across compacted history needs the same predicate as the picker. Keep only the page,
    // a bounded text prefix for each candidate and the stored byte length of its attachment column.
    private static IEnumerable<PromptHead> PromptHeads(SqliteTransaction tx, string id, bool descending, CancellationToken token)
    {
        using var select = Command(tx, $"""
            SELECT id, timestamp, COALESCE(octet_length(attachments),0)>2,
                   CASE WHEN octet_length(content)<=2048 THEN content END,
                   CASE WHEN octet_length(content)<=8192 AND EXISTS(
                       SELECT 1 FROM mixture_prompts WHERE message_id=messages.id) THEN content END
            FROM messages WHERE session_id=$id AND visible=1 AND role='user' AND summary_for IS NULL
                AND NOT EXISTS(SELECT 1 FROM interrupted_messages WHERE message_id=messages.id)
            ORDER BY id {(descending ? "DESC" : "ASC")}
            """, ("id", id));
        using var row = select.ExecuteReader();
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            long sequence = row.GetInt64(0);
            bool attachments = row.GetBoolean(2);
            string? text = Text(row, 4) ?? (Text(row, 3) is { } body ? HumanPrompt.Text(body, attachments) :
                PromptOpening(tx, sequence, attachments, token));
            if (text != null)
                yield return new(sequence, Utc(row.GetInt64(1)), attachments, text);
        }
    }

    private static string? PromptOpening(SqliteTransaction tx, long sequence, bool attachments, CancellationToken token)
    {
        using var field = new SqliteBlob(tx.Connection!, "messages", "content", sequence, true);
        Span<byte> bytes = stackalloc byte[2048];
        field.ReadExactly(bytes);
        Span<char> chars = stackalloc char[2048];
        string opening = new(chars[..Encoding.UTF8.GetDecoder().GetChars(bytes, chars, flush: false)]);
        return HumanPrompt.Opening(field, opening, attachments, token);
    }

    private static string PromptSnippet(string text)
    {
        // Leave enough lookahead to recognize an attached context boundary at the end of the preview.
        string opening = AttachedContext.Original(text[..Math.Min(text.Length, 400)]);
        string clean = Whitespace().Replace(Invisible().Replace(opening, ""), " ").Trim();
        if (clean.Length <= 160) return clean;
        return clean[..(char.IsLowSurrogate(clean[160]) ? 159 : 160)] + "…";
    }
}
