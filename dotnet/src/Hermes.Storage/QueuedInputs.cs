using System.Text;
using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record QueuedInput(string Id, string Text, IReadOnlyList<string> FileNames);
public sealed record QueueClaim(string InputId, string? Model, string? Workspace,
    IReadOnlyList<string>? ExpectedOrder = null)
{
    // Freeze the approval. A mutable queue changing underneath a sender cannot extend its authority.
    public IReadOnlyList<string> ExpectedOrder { get; } = Array.AsReadOnly(ExpectedOrder?.ToArray() ?? [InputId]);

    public bool Matches(IReadOnlyList<QueuedInput> queue) => MatchesOrder(queue.Select(item => item.Id));

    internal bool MatchesOrder(IEnumerable<string> ids) => ExpectedOrder.Count > 0 && InputId == ExpectedOrder[0] &&
        ExpectedOrder.SequenceEqual(ids, StringComparer.Ordinal);
}

public sealed partial class SessionStore
{
    private const int QueueLimit = 12;
    private const int QueueBytes = 64 * 1024 * 1024;

    private static void CheckInput(string text, int fileCount)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (fileCount == 0 && string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Enter a message or attach a file.");
        if (text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > 128 * 1024)
            throw new ArgumentException("Choose up to 128 KiB of text without NUL characters.");
    }

    /// <summary>Save the payload before clearing the corresponding draft. Items have no permission to run on their own.</summary>
    public QueuedInput EnqueueInput(string sessionId, string text, IReadOnlyList<ChatAttachment> files,
        string? expectedDraft = null, IReadOnlyList<string>? expectedOrder = null)
    {
        var review = expectedOrder?.ToArray();
        var attachments = files.Take(6).ToArray();
        CheckInput(text, attachments.Length);
        if (attachments.Length > 5 || attachments.Any(file => file.Name.Length > 1024 || file.MediaType.Length > 128 ||
            file.DataBase64.Length > 6_990_508))
            throw new ArgumentException("Queue at most five attachments of 5 MiB each.");
        var payload = JsonSerializer.Serialize(attachments);
        var item = new QueuedInput(Guid.NewGuid().ToString("N"), text,
            Array.AsReadOnly(attachments.Select(file => file.Name).ToArray()));
        var bytes = Encoding.UTF8.GetByteCount(payload);
        using var guard = expectedDraft == null ? null : BeforeDraftWrite?.Invoke(sessionId);
        return Write(tx =>
        {
            var session = PrivateQueue(tx, sessionId);
            if (session.Archived) throw new InvalidOperationException("Restore this archived chat before adding messages.");
            if (review != null) QueueOrder(tx, sessionId, review);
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
        if (Require(tx, sessionId).ApiManaged) return Array.Empty<QueuedInput>();
        using var select = Command(tx, """
            SELECT id, content, names FROM queued_inputs WHERE session_id=$session ORDER BY priority, seq
            """, ("session", sessionId));
        using var row = select.ExecuteReader();
        var result = new List<QueuedInput>();
        while (row.Read())
            result.Add(new(row.GetString(0), row.GetString(1),
                Array.AsReadOnly(JsonSerializer.Deserialize<string[]>(row.GetString(2))!)));
        return (IReadOnlyList<QueuedInput>)result.AsReadOnly();
    });

    public ChatMessage QueuedMessage(string sessionId, string inputId, IReadOnlyList<string>? expectedOrder = null)
    {
        var review = expectedOrder?.ToArray();
        return Read(tx =>
        {
            PrivateQueue(tx, sessionId);
            if (review != null) QueueOrder(tx, sessionId, review);
            using var select = Command(tx, """
                SELECT content, attachments FROM queued_inputs WHERE session_id=$session AND id=$input
                """, ("session", sessionId), ("input", inputId));
            using var row = select.ExecuteReader();
            if (!row.Read()) throw QueueChanged();
            var files = JsonSerializer.Deserialize<ChatAttachment[]>(row.GetString(1)) ?? throw QueueChanged();
            return new ChatMessage("user", row.GetString(0), Attachments: Array.AsReadOnly(files));
        });
    }

    private SessionInfo PrivateQueue(SqliteTransaction tx, string id)
    {
        var session = Require(tx, id);
        if (session.ApiManaged)
            throw new InvalidOperationException("Branch this shared API chat before queuing private messages.");
        return session;
    }

    private static List<string> QueueOrder(SqliteTransaction tx, string id, IReadOnlyList<string>? review)
    {
        using var select = Command(tx, """
            SELECT id FROM queued_inputs WHERE session_id=$id ORDER BY priority,seq LIMIT $limit
            """, ("id", id), ("limit", QueueLimit + 1));
        using var row = select.ExecuteReader();
        var ids = new List<string>();
        while (row.Read()) ids.Add(row.GetString(0));
        if (ids.Count > QueueLimit || review != null && !ids.SequenceEqual(review, StringComparer.Ordinal))
            throw QueueChanged();
        return ids;
    }

    private T ChangeQueue<T>(string id, IReadOnlyList<string>? expectedOrder,
        Func<SqliteTransaction, List<string>, T> change)
    {
        var review = expectedOrder?.ToArray();
        return Write(tx =>
        {
            PrivateQueue(tx, id);
            return change(tx, QueueOrder(tx, id, review));
        });
    }

    public string EditQueuedInput(string sessionId, string inputId, string text, IReadOnlyList<string>? expectedOrder = null) =>
        ChangeQueue(sessionId, expectedOrder, (tx, _) =>
        {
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

    public void PrioritizeInput(string sessionId, string inputId, IReadOnlyList<string>? expectedOrder = null) =>
        MoveInput(sessionId, inputId, 0, expectedOrder);

    /// <summary>Move to a zero-based final position in the exact queue the operator reviewed.</summary>
    public void MoveQueuedInput(string sessionId, string inputId, int targetIndex, IReadOnlyList<string> expectedOrder)
    {
        ArgumentNullException.ThrowIfNull(expectedOrder);
        MoveInput(sessionId, inputId, targetIndex, expectedOrder);
    }

    private void MoveInput(string sessionId, string inputId, int targetIndex, IReadOnlyList<string>? expectedOrder) =>
        ChangeQueue(sessionId, expectedOrder, (tx, ids) =>
        {
            int prior = ids.IndexOf(inputId);
            if (prior < 0) throw QueueChanged();
            if ((uint)targetIndex >= (uint)ids.Count) throw new ArgumentOutOfRangeException(nameof(targetIndex));
            if (prior == targetIndex) return false;
            ids.RemoveAt(prior);
            ids.Insert(targetIndex, inputId);
            // Keep the reordered prefix strictly negative so default priority inserts stay last.
            using var move = Command(tx, """
                UPDATE queued_inputs SET priority=$priority WHERE session_id=$session AND id=$input
                """, ("session", sessionId), ("priority", 0), ("input", inputId));
            for (int i = 0; i < ids.Count; i++)
            {
                move.Parameters["$priority"].Value = i - ids.Count;
                move.Parameters["$input"].Value = ids[i];
                if (move.ExecuteNonQuery() != 1) throw QueueChanged();
            }
            return true;
        });

    public void RemoveQueuedInput(string sessionId, string inputId, IReadOnlyList<string>? expectedOrder = null) =>
        ChangeQueue(sessionId, expectedOrder, (tx, _) =>
        {
            using var remove = Command(tx, "DELETE FROM queued_inputs WHERE session_id=$session AND id=$input",
                ("session", sessionId), ("input", inputId));
            if (remove.ExecuteNonQuery() != 1) throw QueueChanged();
            return true;
        });

    public int ClearQueuedInputs(string sessionId, IReadOnlyList<string> expectedOrder)
    {
        ArgumentNullException.ThrowIfNull(expectedOrder);
        return ChangeQueue(sessionId, expectedOrder, (tx, ids) =>
        {
            using var clear = Command(tx, "DELETE FROM queued_inputs WHERE session_id=$session", ("session", sessionId));
            if (clear.ExecuteNonQuery() != ids.Count) throw QueueChanged();
            return ids.Count;
        });
    }

    private static InvalidOperationException QueueChanged() =>
        new("The queue changed. Review the remaining messages before continuing.");

    private IReadOnlyList<ChatMessage> ConsumeQueuedInput(SqliteTransaction tx, string id, QueueClaim claim,
        IReadOnlyList<ChatMessage> messages)
    {
        var session = PrivateQueue(tx, id);
        if (session.Archived || session.Model != claim.Model || session.Workspace != claim.Workspace ||
            !claim.MatchesOrder(QueueOrder(tx, id, null)) || messages.Count is < 1 or > 2)
            throw QueueChanged();
        // Compare and append the same immutable payload, even when a caller supplied mutable buffers.
        var input = messages[^1];
        if (input.Role != "user" || input.IsError || input.Reasoning != null || input.ToolCalls != null ||
            input.ToolCallId != null || input.ToolName != null) throw QueueChanged();
        var files = input.Attachments?.ToArray() ?? [];
        using var consume = Command(tx, """
            DELETE FROM queued_inputs
            WHERE session_id=$session AND id=$input AND content=$text AND attachments=$files
            """, ("session", id), ("input", claim.InputId), ("text", input.Content),
            ("files", JsonSerializer.Serialize(files)));
        if (consume.ExecuteNonQuery() != 1) throw QueueChanged();
        var committed = input with { Attachments = Array.AsReadOnly(files) };
        if (messages.Count == 1) return [committed];
        var prefix = messages[0];
        if (prefix.Role is not ("system" or "developer"))
            throw new ArgumentException("Only a system prompt may precede the queued input.", nameof(messages));
        return [prefix, committed];
    }
}
