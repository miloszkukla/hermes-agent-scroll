using Hermes.Context;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record ApiRewindReceipt(long TargetMessageId, string Content, int RewoundCount, long? NewHeadId)
{
    public override string ToString() => $"Rewound {RewoundCount} messages";
}

public sealed partial class SessionStore
{
    private const string RewindBarrier = "(visible=0 OR active=0 OR summary_for IS NOT NULL)";

    // Display hint for an authorized mount, including read-only archived chats. CheckRewindTarget
    // repeats the barrier check inside the writer transaction rather than trusting this observation.
    internal long ApiRewindBoundary(string id, string? expectedWorkspace) => Read(tx =>
    {
        using var select = Command(tx, $"""
            SELECT COALESCE((SELECT MAX(COALESCE(summary_for,id)) FROM messages
                WHERE session_id=$id AND {RewindBarrier}),0)
            FROM sessions s JOIN api_managed a ON a.session_id=s.id
            WHERE s.id=$id AND s.profile=$profile AND s.workspace IS $workspace
            """, ("id", id), ("profile", Profile), ("workspace", expectedWorkspace));
        return (long)(select.ExecuteScalar() ?? throw Missing());
    });

    // Private audit data never enters the live transcript, FTS, transcript exports or portable backups.
    // The receipt and all archived rows share the API marker's lifetime.
    private static void ApiRewindSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS api_rewinds (
                session_id TEXT NOT NULL REFERENCES api_managed(session_id) ON DELETE CASCADE,
                operation_id TEXT NOT NULL,
                target INTEGER NOT NULL,
                new_head INTEGER,
                created INTEGER NOT NULL,
                PRIMARY KEY(session_id,operation_id)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS api_rewind_messages (
                session_id TEXT NOT NULL,
                operation_id TEXT NOT NULL,
                id INTEGER NOT NULL,
                role TEXT NOT NULL,
                content TEXT NOT NULL,
                timestamp INTEGER NOT NULL,
                tool_calls TEXT,
                tool_call_id TEXT,
                tool_name TEXT,
                is_error INTEGER NOT NULL,
                attachments TEXT,
                reasoning TEXT,
                active INTEGER NOT NULL,
                visible INTEGER NOT NULL,
                summary_for INTEGER,
                PRIMARY KEY(session_id,operation_id,id),
                FOREIGN KEY(session_id,operation_id) REFERENCES api_rewinds(session_id,operation_id) ON DELETE CASCADE
            ) STRICT, WITHOUT ROWID;
            """);
        schema.ExecuteNonQuery();
    }

    private string RequireApiRewindScope(SqliteTransaction tx, string id, string? expectedWorkspace, string operationId)
    {
        if (!Guid.TryParseExact(operationId, "N", out var nonce) || nonce == Guid.Empty)
            throw new ArgumentException("Expected a rewind operation ID.", nameof(operationId));
        using var check = Command(tx, """
            SELECT 1 FROM sessions s JOIN api_managed a ON a.session_id=s.id
            WHERE s.id=$id AND s.profile=$profile AND s.workspace IS $workspace AND s.archived=0
            """, ("id", id), ("profile", Profile), ("workspace", expectedWorkspace));
        if (check.ExecuteScalar() == null) throw Missing();
        return nonce.ToString("N");
    }

    // Authorization in the gateway registry must precede both the write and crash reconciliation.
    internal ApiRewindReceipt? ApiRewindResult(string id, string? expectedWorkspace, string operationId) =>
        Read(tx => RewindResult(tx, id, RequireApiRewindScope(tx, id, expectedWorkspace, operationId)));

    private static ApiRewindReceipt? RewindResult(SqliteTransaction tx, string id, string operation)
    {
        using var select = Command(tx, """
            SELECT r.target, m.content, (SELECT count(*) FROM api_rewind_messages
                WHERE session_id=$id AND operation_id=$operation), r.new_head
            FROM api_rewinds r JOIN api_rewind_messages m
                ON m.session_id=r.session_id AND m.operation_id=r.operation_id AND m.id=r.target
            WHERE r.session_id=$id AND r.operation_id=$operation
            """, ("id", id), ("operation", operation));
        using var row = select.ExecuteReader();
        return row.Read() ? new(row.GetInt64(0), row.GetString(1), row.GetInt32(2),
            row.IsDBNull(3) ? null : row.GetInt64(3)) : null;
    }

    internal ApiRewindReceipt ApiRewind(string id, string? expectedWorkspace, long targetMessageId, string operationId) =>
        Write(tx =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetMessageId);
            var operation = RequireApiRewindScope(tx, id, expectedWorkspace, operationId);
            if (RewindResult(tx, id, operation) is { } receipt)
                return receipt.TargetMessageId == targetMessageId ? receipt
                    : throw new InvalidOperationException("This operation already rewound a different prompt.");

            CheckRewindTarget(tx, id, targetMessageId);
            CheckPromptBoundary(tx, id, targetMessageId, activeOnly: true);
            // Earlier summaries can have newer physical IDs. Only the visible suffix is removed.
            using var record = Command(tx, $"""
                INSERT INTO api_rewinds(session_id,operation_id,target,new_head,created)
                SELECT $id,$operation,$target,max(m.id),$now FROM messages m
                WHERE m.session_id=$id AND m.visible=1 AND m.id<$target{ConversationRoles};
                INSERT INTO api_rewind_messages(session_id,operation_id,id,role,content,timestamp,tool_calls,
                    tool_call_id,tool_name,is_error,attachments,reasoning,active,visible,summary_for)
                SELECT $id,$operation,{TranscriptColumns}
                FROM messages m WHERE m.session_id=$id AND m.visible=1 AND m.id>=$target;
                DELETE FROM messages WHERE session_id=$id AND visible=1 AND id>=$target;
                UPDATE sessions SET updated=$now WHERE id=$id;
                """, ("id", id), ("operation", operation), ("target", targetMessageId),
                ("now", DateTimeOffset.UtcNow.UtcTicks));
            record.ExecuteNonQuery();
            return RewindResult(tx, id, operation) ?? throw new InvalidOperationException("Unable to record the rewind.");
        });

    private static void CheckRewindTarget(SqliteTransaction tx, string id, long target)
    {
        using var query = Command(tx, $"""
            SELECT content FROM messages
            WHERE session_id=$id AND id=$target AND visible=1 AND active=1 AND role='user' AND is_error=0
                AND (attachments IS NULL OR attachments='[]') AND (tool_calls IS NULL OR tool_calls='[]')
                AND tool_call_id IS NULL AND tool_name IS NULL AND reasoning IS NULL
                AND octet_length(content)<=3145728
                AND NOT EXISTS (
                    SELECT 1 FROM messages WHERE session_id=$id AND COALESCE(summary_for,id)>=$target
                        AND {RewindBarrier}
                )
            """, ("id", id), ("target", target));
        if (query.ExecuteScalar() is not string text || text.Length > 1_048_576 ||
            HumanPrompt.Text(text, false) != text || AttachedContext.IsExpanded(text))
            throw new InvalidOperationException("Choose an active, uncompressed text prompt to rewind.");
    }
}
