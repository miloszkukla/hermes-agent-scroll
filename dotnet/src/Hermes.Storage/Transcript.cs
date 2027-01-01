using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private sealed record StoredMessage(ChatMessage Message, bool Active = true, bool Visible = true, long? SummaryFor = null);

    /// <summary>Original transcript in insertion order, including turns archived by compaction.</summary>
    public IReadOnlyList<ChatMessage> Messages(string id) => Read(tx =>
        Rows(tx, id, "m.visible=1").Select(row => row.Message).ToArray());

    /// <summary>Model history in replay order, including summaries in place of compacted rows.</summary>
    public IReadOnlyList<ChatMessage> ActiveMessages(string id) => Read(tx =>
        Rows(tx, id, "m.active=1").Select(row => row.Message).ToArray());

    /// <summary>Visible transcript without archived turns or hidden replay summaries.</summary>
    public IReadOnlyList<ChatMessage> VisibleActiveMessages(string id) => Read(tx =>
        Rows(tx, id, "m.active=1 AND m.visible=1").Select(row => row.Message).ToArray());

    /// <summary>
    /// Add this profile's instructions to an imported conversation without renumbering
    /// its existing turns. Position zero is reserved for this hidden replay prefix.
    /// </summary>
    public void EnsureSystemPrompt(string id, string prompt) => Write(tx =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        Require(tx, id);
        using var select = Command(tx, """
            SELECT role FROM messages WHERE session_id=$id AND active=1
            ORDER BY COALESCE(summary_for,id) LIMIT 1
            """, ("id", id));
        if (select.ExecuteScalar() is not ("system" or "developer"))
            InsertMessage(tx, id, new StoredMessage(new("system", prompt), Visible: false, SummaryFor: 0));
    });

    private const string TranscriptColumns = """
        m.id, m.role, m.content, m.timestamp, m.tool_calls, m.tool_call_id, m.tool_name,
        m.is_error, m.attachments, m.reasoning, m.active, m.visible, m.summary_for
        """;

    private static StoredMessage ReadStoredMessage(SqliteDataReader row)
    {
        long? summaryFor = row.IsDBNull(12) ? null : row.GetInt64(12);
        var message = new ChatMessage(
            row.GetString(1), row.GetString(2),
            row.IsDBNull(4) ? null : JsonSerializer.Deserialize<ToolCall[]>(row.GetString(4)),
            Text(row, 5), Text(row, 6), row.GetBoolean(7), summaryFor ?? row.GetInt64(0), Utc(row.GetInt64(3)),
            row.IsDBNull(8) ? null : JsonSerializer.Deserialize<ChatAttachment[]>(row.GetString(8)), Text(row, 9));
        return new StoredMessage(message, row.GetBoolean(10), row.GetBoolean(11), summaryFor);
    }

    private IEnumerable<StoredMessage> Rows(SqliteTransaction tx, string id, string projection = "1")
    {
        using var select = Command(tx, $"""
            SELECT {TranscriptColumns}
            FROM messages m JOIN sessions s ON s.id=m.session_id
            WHERE m.session_id=$id AND s.profile=$profile AND {projection}
            ORDER BY COALESCE(m.summary_for,m.id), m.id
            """, ("id", id), ("profile", Profile));
        using var row = select.ExecuteReader();
        while (row.Read())
            yield return ReadStoredMessage(row);
    }

    public ChatMessage Append(string id, ChatMessage message) => AppendBatch(id, [message])[0];

    public IReadOnlyList<ChatMessage> AppendBatch(string id, IReadOnlyList<ChatMessage> messages) =>
        AppendBatch(id, messages, null);

    public IReadOnlyList<ChatMessage> AppendBatch(string id, IReadOnlyList<ChatMessage> messages, QueueClaim? queued) =>
        AppendBatch(id, messages, queued, null);

    internal IReadOnlyList<ChatMessage> AppendBatch(string id, IReadOnlyList<ChatMessage> messages, QueueClaim? queued,
        PromptPolicy? policy, string? initialTitle = null, SessionInfo? expectedSession = null,
        SessionRoute? expectedRoute = null, LiveBoundary? expectedLive = null, InputSource? expectedInput = null,
        ReplyWrite? quote = null) => Write(tx =>
    {
        if (quote != null)
        {
            if (expectedInput != null || expectedSession != null || expectedLive != null) throw ChangedQuote();
            expectedLive = quote.Source.Chat;
        }
        if (expectedInput != null)
        {
            CheckInputSource(tx, id, expectedInput);
            expectedLive = expectedInput.Boundary;
        }
        if (expectedLive != null && (queued != null || expectedLive.Queued || expectedLive.Automatic ||
            expectedLive != ReadLiveBoundary(tx, id)))
            throw new InvalidOperationException("The private chat changed. Review it before sharing again.");
        if (expectedSession != null && (expectedSession.ApiManaged || expectedSession.Archived ||
            expectedSession != Require(tx, id) || expectedRoute != Route(tx, id)))
            throw new InvalidOperationException("The private conversation changed. Review the bundle again.");
        if (expectedSession != null) QueueOrder(tx, id, []);
        if (queued != null) messages = ConsumeQueuedInput(tx, id, queued, messages);
        // A rejected input must not expose its text in an otherwise empty chat's title.
        if (initialTitle != null && messages.Count != 0) SuggestTitle(tx, id, initialTitle);
        using var update = Command(tx, "UPDATE sessions SET updated=$now WHERE id=$id AND profile=$profile",
            ("now", DateTimeOffset.UtcNow.UtcTicks), ("id", id), ("profile", Profile));
        if (update.ExecuteNonQuery() != 1)
            throw Missing();
        var result = new ChatMessage[messages.Count];
        for (int i = 0; i < messages.Count; i++)
            result[i] = InsertMessage(tx, id, new StoredMessage(messages[i]));
        if (quote != null) SaveQuote(tx, id, quote, result[^1]);
        if (Array.FindLast(result, CompletedReply) is { } reply)
            RecordCompletion(tx, id, reply);
        TrackReactionRows(tx, id, result);
        if (policy != null)
        {
            if (result is not [{ Role: "system" }, { Role: "user" }])
                throw new InvalidOperationException("A local prompt requires an opening system and user message.");
            EnrollPrompt(tx, id, result[0].Sequence, policy);
        }
        return result;
    });

    private static ChatMessage InsertMessage(SqliteTransaction tx, string id, StoredMessage row)
    {
        var message = row.Message;
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Role);
        ArgumentNullException.ThrowIfNull(message.Content);
        var timestamp = message.Timestamp ?? DateTimeOffset.UtcNow;
        using var insert = Command(tx, """
            INSERT INTO messages(session_id, role, content, timestamp, tool_calls, tool_call_id, tool_name, is_error,
                                 attachments, reasoning, active, visible, summary_for)
            VALUES($id, $role, $content, $timestamp, $calls, $callId, $name, $error,
                   $attachments, $reasoning, $active, $visible, $summary)
            RETURNING id
            """, ("id", id), ("role", message.Role), ("content", message.Content), ("timestamp", timestamp.UtcTicks),
            ("calls", message.ToolCalls is null ? null : JsonSerializer.Serialize(message.ToolCalls)),
            ("callId", message.ToolCallId), ("name", message.ToolName), ("error", message.IsError),
            ("attachments", message.Attachments is null ? null : JsonSerializer.Serialize(message.Attachments)),
            ("reasoning", message.Reasoning), ("active", row.Active), ("visible", row.Visible), ("summary", row.SummaryFor));
        long sequence = (long)insert.ExecuteScalar()!;
        return message with { Sequence = row.SummaryFor ?? sequence, Timestamp = timestamp };
    }

    /// <summary>
    /// Replace a range in the model projection only. The summary inherits the end
    /// position so stable anchors and rows appended during summarization survive.
    /// </summary>
    public void Compact(string id, long throughSequence, ChatMessage summary, long afterSequence = 0) => Write(tx =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(throughSequence, afterSequence);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary.Content);
        Require(tx, id);
        if (afterSequence != 0)
            CheckBoundary(tx, id, afterSequence, active: true);
        CheckBoundary(tx, id, throughSequence, active: true);
        using var archive = Command(tx, """
            DELETE FROM messages WHERE session_id=$id AND visible=0
                AND COALESCE(summary_for,id)>$after AND COALESCE(summary_for,id)<=$through;
            UPDATE messages SET active=0 WHERE session_id=$id AND visible=1 AND id>$after AND id<=$through;
            """, ("id", id), ("after", afterSequence), ("through", throughSequence));
        archive.ExecuteNonQuery();
        InsertMessage(tx, id, new StoredMessage(summary, Visible: false, SummaryFor: throughSequence));
    });

    public SessionInfo Branch(string id, long? throughSequence = null, bool apiManaged = false) =>
        Write(tx => Fork(tx, id, throughSequence, before: false, apiManaged: apiManaged));

    /// <summary>Create an independent history for edit or retry. The original turn remains unchanged.</summary>
    public SessionInfo BranchBefore(string id, long sequence) =>
        Write(tx => Fork(tx, id, sequence, before: true));

    private SessionInfo Fork(SqliteTransaction tx, string id, long? boundary, bool before, bool apiManaged = false)
    {
        var source = Require(tx, id);
        if (apiManaged && !source.ApiManaged) throw Missing();
        if (boundary is long sequence)
        {
            if (before)
            {
                using var find = Command(tx, """
                    SELECT role FROM messages WHERE session_id=$id AND id=$sequence AND visible=1
                    """, ("id", id), ("sequence", sequence));
                if (find.ExecuteScalar() as string != "user")
                    throw new ArgumentException("Select a user message from this conversation.", nameof(boundary));
            }
            else
                CheckBoundary(tx, id, sequence, active: false);
        }
        var title = BranchTitle(tx, source.Title, apiManaged, source.Workspace);
        var copy = InsertSession(tx, title, source.Workspace, source.Model, id, apiManaged: apiManaged);
        if (!apiManaged && !source.ApiManaged && Route(tx, id) is { } route) Bind(tx, copy.Id, route);
        using var clone = Command(tx, """
            INSERT INTO messages(session_id, role, content, timestamp, tool_calls, tool_call_id, tool_name,
                                 is_error, attachments, reasoning, active, visible, summary_for)
            SELECT $copy, role, content, timestamp, tool_calls, tool_call_id, tool_name,
                   is_error, attachments, reasoning, NOT EXISTS(SELECT 1 FROM interrupted_messages WHERE message_id=messages.id),
                   visible, summary_for
            FROM messages WHERE session_id=$id AND ((visible=1 AND id<=$end) OR summary_for=0) ORDER BY id
            """, ("copy", copy.Id), ("id", id), ("end", boundary.HasValue ? boundary.Value - (before ? 1 : 0) : long.MaxValue));
        clone.ExecuteNonQuery();
        CopyMixturePrompts(tx, id, copy.Id);
        CopyInterruptedMessages(tx, id, copy.Id);
        return Require(tx, copy.Id);
    }

    private static void CheckBoundary(SqliteTransaction tx, string id, long sequence, bool active)
    {
        using var check = Command(tx, $"""
            SELECT COALESCE(summary_for,id), role, COALESCE(tool_calls<>'[]',0) FROM messages
            WHERE session_id=$id AND {(active ? "active" : "visible")}=1 AND COALESCE(summary_for,id)>=$sequence
            ORDER BY COALESCE(summary_for,id) LIMIT 2
            """, ("id", id), ("sequence", sequence));
        using var rows = check.ExecuteReader();
        if (!rows.Read() || rows.GetInt64(0) != sequence)
            throw new ArgumentException("The selected message is no longer available.", nameof(sequence));
        bool awaitingTool = rows.GetBoolean(2);
        if (awaitingTool || (rows.Read() && rows.GetString(1) == "tool"))
            throw new ArgumentException("The selection splits a tool call from its result.", nameof(sequence));
    }

    [GeneratedRegex(@" #[0-9]+$")]
    private static partial Regex NumberedTitle();

    private string BranchTitle(SqliteTransaction tx, string parentTitle, bool apiManaged = false, string? workspace = null)
    {
        string stem = NumberedTitle().Replace(parentTitle, "");
        using var taken = Command(tx, """
            SELECT 1 FROM sessions s WHERE s.profile=$profile AND s.title=$title COLLATE chat_title
              AND EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)=$api
              AND ($api=0 OR s.workspace IS $workspace) LIMIT 1
            """, ("profile", Profile), ("title", ""), ("api", apiManaged), ("workspace", workspace));
        for (int number = 2; ; number++)
        {
            string suffix = " #" + number;
            string title = string.Concat(stem.EnumerateRunes().Take(100 - suffix.Length)) + suffix;
            taken.Parameters["$title"].Value = title;
            if (taken.ExecuteScalar() is null)
                return title;
        }
    }
}
