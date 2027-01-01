using Hermes.Context;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record SavedMessage(string Role, string Text, decimal Timestamp, int Attachments, int ToolCalls)
{
    public override string ToString() => Role;
}

internal sealed class SaveSnapshot(SessionStore owner, string id, DateTimeOffset created, int visibleCount, long revision,
    long tail, IReadOnlyList<SavedMessage> messages, int attachmentCount, int toolCount)
{
    internal string Id { get; } = id;
    internal IReadOnlyList<SavedMessage> Messages { get; } = messages;
    internal int AttachmentCount { get; } = attachmentCount;
    internal int ToolCount { get; } = toolCount;
    private int _claimed;

    internal bool Claim(SessionStore source, SessionInfo session, long currentRevision, long currentTail) =>
        ReferenceEquals(owner, source) && session.Id == Id && session.CreatedAt == created &&
        visibleCount == session.MessageCount && revision == currentRevision && tail == currentTail &&
        Interlocked.Exchange(ref _claimed, 1) == 0;
}

public sealed partial class SessionStore
{
    private const int SaveRowLimit = 10_000, SaveTextBytes = 4 * 1024 * 1024, SaveMetadataBytes = 64 * 1024 * 1024;
    private const string SaveFilter = """
        FROM messages WHERE session_id=$id AND visible=1 AND summary_for IS NULL
            AND role IN ('user','assistant','tool') AND is_error=0
            AND (role='tool' OR (tool_call_id IS NULL AND tool_name IS NULL))
        """;

    // Work on one committed private snapshot. Check lengths before SQLite parses any embedded
    // JSON. Only the counts cross the reader boundary, never the tool arguments or media.
    internal SaveSnapshot ReadForSave(string id, CancellationToken token = default) => ReadTranscript(token, tx =>
    {
        var (session, _) = SideDestination(tx, id, false, null);
        if (session.MessageCount > SaveRowLimit)
            throw new InvalidDataException("This chat exceeds the 10,000 row limit for /save.");
        using (var budget = Command(tx, $"""
            SELECT COALESCE(SUM(CASE WHEN role='tool' THEN 0 ELSE octet_length(content) END),0),
                COALESCE(SUM(COALESCE(octet_length(attachments),0)+COALESCE(octet_length(tool_calls),0)),0)
            {SaveFilter}
            """, ("id", id)))
        using (var count = budget.ExecuteReader())
        {
            count.Read();
            if (count.GetInt64(0) > SaveTextBytes || count.GetInt64(1) > SaveMetadataBytes)
                throw new InvalidDataException("This chat exceeds the /save limits of 4 MiB of text or 64 MiB of attachment and tool metadata.");
        }

        using var select = Command(tx, $"""
            SELECT id, role, timestamp, CASE WHEN role='tool' THEN 0 ELSE octet_length(content) END,
                CASE WHEN attachments IS NULL THEN 0
                    WHEN NOT json_valid(attachments) THEN -1
                    WHEN json_type(attachments)='array' THEN json_array_length(attachments) ELSE -1 END,
                CASE WHEN tool_calls IS NULL THEN 0
                    WHEN NOT json_valid(tool_calls) THEN -1
                    WHEN json_type(tool_calls)='array' THEN json_array_length(tool_calls) ELSE -1 END
            {SaveFilter} ORDER BY id
            """, ("id", id));
        using var row = select.ExecuteReader();
        var messages = new List<SavedMessage>();
        int files = 0, calls = 0;
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            int attachments = row.GetInt32(4), tools = row.GetInt32(5);
            if (attachments < 0 || tools < 0)
                throw new InvalidDataException("This chat has unreadable attachment or tool metadata.");
            string role = row.GetString(1);
            if (role == "tool")
            {
                files += attachments;
                continue;
            }

            var bytes = new byte[row.GetInt32(3)];
            if (bytes.Length != 0)
            {
                using var field = new SqliteBlob(tx.Connection!, "messages", "content", row.GetInt64(0), true);
                field.ReadExactly(bytes);
            }
            string text;
            try { text = AttachedContext.Original(SideText.GetString(bytes)); }
            catch (System.Text.DecoderFallbackException)
            {
                throw new InvalidDataException("This chat has unreadable UTF-8 text.");
            }
            // Fail closed on mixed newlines or legacy payloads without a canonical wrapper.
            int marker = text.IndexOf("--- Attached Context ---", StringComparison.Ordinal);
            if (marker >= 0) text = text[..marker].TrimEnd();
            if (role == "user")
            {
                if (HumanPrompt.Text(text, attachments != 0) is not { } prompt) continue;
                text = prompt;
            }
            else if (role == "assistant")
                text = InlineReasoning.ForTranscript(text, token);
            if (string.IsNullOrWhiteSpace(text) && attachments == 0 && tools == 0) continue;
            messages.Add(new(role, text, Epoch(Utc(row.GetInt64(2))), attachments, tools));
            files += attachments;
            calls += tools;
        }
        if (messages.Count == 0)
            throw new InvalidOperationException("This private chat has no committed conversation to save.");
        return new SaveSnapshot(this, id, session.CreatedAt, session.MessageCount, SideRevision(tx, id),
            SaveTail(tx, id), messages.AsReadOnly(), files, calls);
    });

    private static long SaveTail(SqliteTransaction tx, string id)
    {
        using var query = Command(tx, "SELECT COALESCE(MAX(id),0) FROM messages WHERE session_id=$id AND visible=1", ("id", id));
        return (long)query.ExecuteScalar()!;
    }

    // No lock over rendering, operator review or file staging. Protect the create-new move
    // from concurrent edits by other profile processes with the normal writer transaction.
    internal void PublishSave(SaveSnapshot snapshot, Action move, CancellationToken token = default) => Write(tx =>
    {
        token.ThrowIfCancellationRequested();
        var (session, _) = SideDestination(tx, snapshot.Id, false, null);
        if (!snapshot.Claim(this, session, SideRevision(tx, session.Id), SaveTail(tx, session.Id)))
            throw new InvalidOperationException("The conversation changed during review. Preview it again before saving.");
        token.ThrowIfCancellationRequested();
        move();
    });
}
