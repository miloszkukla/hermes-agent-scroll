using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

/// <summary>A chronological display window from one committed snapshot. PayloadBytes counts stored UTF-8 text and JSON.</summary>
public sealed record TranscriptPage(SessionInfo Session, IReadOnlyList<ChatMessage> Messages,
    long FirstSequence, long LastSequence, bool HasOlder, bool HasNewer, bool Reset,
    IReadOnlySet<long> PreviewSequences, int PayloadBytes, IReadOnlyDictionary<string, string> LeadingToolArguments);

public sealed partial class SessionStore
{
    private const string ConversationRoles = " AND m.role IN ('user','assistant','tool')";
    private static readonly string ConversationColumns = SessionColumnsFor(ConversationRoles);

    /// <summary>
    /// Read the newest visible messages, a page before an existing sequence, or the next changes after one.
    /// Each cursor must belong to this conversation and view. Reset replaces a stale view at its initial end.
    /// A preview occupies its real sequence but must be expanded via Message before editing or resending.
    /// </summary>
    public TranscriptPage? HistoryPage(string id, long beforeSequence = 0, long afterSequence = 0,
        int limit = 80, int maxBytes = 3 * 1024 * 1024, CancellationToken token = default,
        bool oldest = false, bool conversationOnly = false, bool includeBoundary = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(beforeSequence);
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        if (beforeSequence != 0 && afterSequence != 0)
            throw new ArgumentException("Choose one cursor direction per request.");
        return ReadWindow(id, Math.Max(beforeSequence, afterSequence), afterSequence != 0, includeBoundary, oldest,
            conversationOnly, exact: false, limit, maxBytes, token);
    }

    /// <summary>Open a window at one exact visible row, or return null if the anchor is unavailable.</summary>
    public TranscriptPage? HistoryAround(string id, long sequence, int limit = 80, int maxBytes = 3 * 1024 * 1024,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        return ReadWindow(id, sequence, forward: true, inclusive: true, oldest: false, conversationOnly: false,
            exact: true, limit, maxBytes, token);
    }

    /// <summary>Explicitly load one complete visible row from this conversation, including its attachments.</summary>
    public ChatMessage? Message(string id, long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        return Read(tx =>
        {
            using var select = Command(tx, $"""
                SELECT {TranscriptColumns} FROM messages m JOIN sessions s ON s.id=m.session_id
                WHERE s.profile=$profile AND m.session_id=$id AND m.visible=1 AND m.id=$sequence
                """, ("profile", Profile), ("id", id), ("sequence", sequence));
            using var row = select.ExecuteReader();
            if (!row.Read()) return null;
            var message = ReadStoredMessage(row).Message;
            row.Close();
            TrackReactionRows(tx, id, [message]);
            return message;
        });
    }

    public ChatMessage? LatestUserMessage(string id) => Read(tx =>
    {
        using var select = Command(tx, $"""
            SELECT {TranscriptColumns} FROM messages m JOIN sessions s ON s.id=m.session_id
            WHERE s.profile=$profile AND m.session_id=$id AND m.visible=1 AND m.role='user'
            ORDER BY m.id DESC LIMIT 1
            """, ("profile", Profile), ("id", id));
        using var row = select.ExecuteReader();
        return row.Read() ? ReadStoredMessage(row).Message : null;
    });

    private T ReadTranscript<T>(CancellationToken token, Func<SqliteTransaction, T> operation)
    {
        token.ThrowIfCancellationRequested();
        return Read(tx =>
        {
            token.ThrowIfCancellationRequested();
            using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(_db.Handle!));
            try
            {
                var value = operation(tx);
                token.ThrowIfCancellationRequested();
                return value;
            }
            catch (SqliteException ex) when (token.IsCancellationRequested && ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
            {
                throw new OperationCanceledException("Reading conversation history was canceled.", ex, token);
            }
        });
    }

    private TranscriptPage? ReadWindow(string id, long cursor, bool forward, bool inclusive, bool oldest,
        bool conversationOnly, bool exact, int limit, int maxBytes, CancellationToken token)
    {
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        if (maxBytes is < 128 or > 32 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        return ReadTranscript<TranscriptPage?>(token, tx =>
        {
            var session = Get(tx, id, conversationOnly);
            if (session == null || exact && cursor == 0) return null;
            string roles = conversationOnly ? ConversationRoles : "";
            bool reset = false;
            if (cursor != 0)
            {
                using var check = Command(tx, $"""
                    SELECT 1 FROM messages m WHERE m.session_id=$id AND m.visible=1 AND m.id=$cursor{roles}
                    """, ("id", id), ("cursor", cursor));
                if (check.ExecuteScalar() == null)
                {
                    if (exact) return null;
                    reset = true;
                    cursor = 0;
                }
            }
            if (cursor == 0) forward = oldest;
            var range = SelectRange(tx, id, roles, cursor, forward, inclusive, limit, maxBytes, token);
            var messages = new List<ChatMessage>(range.Count);
            IReadOnlySet<long> previews = FrozenSet<long>.Empty;
            int bytes = range.Bytes;
            if (range.Preview)
            {
                messages.Add(PreviewMessage(tx, id, range.First, maxBytes, out bytes));
                previews = new[] { range.First }.ToFrozenSet();
            }
            else if (range.Count > 0)
            {
                using var select = Command(tx, $"""
                    SELECT {TranscriptColumns} FROM messages m
                    WHERE m.session_id=$id AND m.visible=1 AND m.id BETWEEN $first AND $last{roles}
                    ORDER BY m.id
                    """, ("id", id), ("first", range.First), ("last", range.Last));
                using var row = select.ExecuteReader();
                while (row.Read())
                {
                    token.ThrowIfCancellationRequested();
                    messages.Add(ReadStoredMessage(row).Message);
                }
            }

            if (!range.Preview && !session.ApiManaged) TrackReactionRows(tx, id, messages);
            var arguments = LeadingArguments(tx, id, messages, maxBytes, ref bytes);
            using var sides = Command(tx, $"""
                SELECT EXISTS(SELECT 1 FROM messages m WHERE m.session_id=$id AND m.visible=1 AND m.id<$first{roles}),
                       EXISTS(SELECT 1 FROM messages m WHERE m.session_id=$id AND m.visible=1 AND m.id>$last{roles})
                """, ("id", id), ("first", range.First), ("last", range.Last));
            using var flags = sides.ExecuteReader();
            flags.Read();
            return new(session, messages.AsReadOnly(), range.First, range.Last, flags.GetBoolean(0), flags.GetBoolean(1),
                reset, previews, bytes, arguments);
        });
    }

    private readonly record struct PageRange(long First, long Last, int Count, int Bytes, bool Preview);

    private static PageRange SelectRange(SqliteTransaction tx, string id, string roles, long cursor,
        bool forward, bool inclusive, int limit, int maxBytes, CancellationToken token)
    {
        string order = forward ? "ASC" : "DESC";
        string comparison = cursor == 0 || forward ? ">" : "<";
        if (cursor == 0 || inclusive) comparison += "=";
        // octet_length reads the stored byte lengths from the record header. Only hydrate the selected range.
        using var select = Command(tx, $"""
            SELECT m.id, octet_length(m.role) + octet_length(m.content) + COALESCE(octet_length(m.tool_calls),0)
                + COALESCE(octet_length(m.tool_call_id),0) + COALESCE(octet_length(m.tool_name),0)
                + COALESCE(octet_length(m.attachments),0) + COALESCE(octet_length(m.reasoning),0)
            FROM messages m WHERE m.session_id=$id AND m.visible=1 AND m.id{comparison}$cursor{roles}
            ORDER BY m.id {order} LIMIT $limit
            """, ("id", id), ("cursor", cursor), ("limit", limit));
        using var row = select.ExecuteReader();
        long first = cursor, last = cursor;
        int count = 0, bytes = 0;
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            long sequence = row.GetInt64(0), size = row.GetInt64(1);
            if (size > maxBytes - bytes)
            {
                // A single oversized row is still a usable cursor, never a permanent gap.
                if (count == 0) return new(sequence, sequence, 1, 0, true);
                break;
            }
            if (count == 0 || !forward) first = sequence;
            if (count == 0 || forward) last = sequence;
            bytes += (int)size;
            count++;
        }
        return new(first, last, count, bytes, false);
    }

    private static ChatMessage PreviewMessage(SqliteTransaction tx, string id, long sequence, int maxBytes, out int bytes)
    {
        using var select = Command(tx, """
            SELECT CASE WHEN octet_length(role)<=48 THEN role ELSE 'message' END, timestamp, is_error
            FROM messages WHERE session_id=$id AND visible=1 AND id=$sequence
            """, ("id", id), ("sequence", sequence));
        using var row = select.ExecuteReader();
        if (!row.Read()) throw Missing();
        string role = row.GetString(0);
        int room = Math.Min(4096, maxBytes - Encoding.UTF8.GetByteCount(role));
        using var body = new SqliteBlob(tx.Connection!, "messages", "content", sequence, true);
        byte[] prefix = new byte[Math.Min(room, (int)body.Length)];
        body.ReadExactly(prefix);
        // Flush only at the end of the field. A partial UTF-8 character stays outside this preview.
        Span<char> buffer = stackalloc char[prefix.Length];
        int length = Encoding.UTF8.GetDecoder().GetChars(prefix, buffer, body.Length == prefix.Length);
        string text = new(buffer[..length]);
        if (string.IsNullOrWhiteSpace(text)) text = "Open this message to view its contents.";
        bytes = Encoding.UTF8.GetByteCount(role) + Encoding.UTF8.GetByteCount(text);
        return new(role, text, IsError: row.GetBoolean(2), Sequence: sequence, Timestamp: Utc(row.GetInt64(1)));
    }

    private static IReadOnlyDictionary<string, string> LeadingArguments(SqliteTransaction tx, string id,
        List<ChatMessage> messages, int maxBytes, ref int bytes)
    {
        var empty = FrozenDictionary<string, string>.Empty;
        if (messages.Count == 0 || messages[0].Role != "tool" || bytes == maxBytes) return empty;
        var ids = messages.TakeWhile(m => m.Role == "tool").Select(m => m.ToolCallId)
            .Where(s => !string.IsNullOrEmpty(s)).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return empty;

        // Only a contiguous tool group may borrow arguments. Never hydrate the earlier message or its attachments.
        using var previous = Command(tx, """
            SELECT id, role='tool', role='assistant', COALESCE(octet_length(tool_calls),0)
            FROM messages WHERE session_id=$id AND visible=1 AND id<$first ORDER BY id DESC LIMIT 16
            """, ("id", id), ("first", messages[0].Sequence));
        using var row = previous.ExecuteReader();
        while (row.Read())
        {
            if (row.GetBoolean(1)) continue;
            long size = row.GetInt64(3);
            if (!row.GetBoolean(2) || size == 0 || size > Math.Min(maxBytes - bytes, 65536)) return empty;
            using var select = Command(tx, """
                SELECT tool_calls FROM messages WHERE session_id=$id AND visible=1 AND id=$sequence
                """, ("id", id), ("sequence", row.GetInt64(0)));
            if (select.ExecuteScalar() is not string calls) return empty;
            bytes += (int)size;
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                foreach (var call in JsonSerializer.Deserialize<ToolCall[]>(calls) ?? [])
                    if (call is { Id: not null, Arguments: not null } && ids.Contains(call.Id))
                        result.TryAdd(call.Id, call.Arguments);
            }
            catch (JsonException) { return empty; }
            return result.ToFrozenDictionary(StringComparer.Ordinal);
        }
        return empty;
    }
}
