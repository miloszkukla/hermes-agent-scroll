using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record ApiDiscardProof(string Identity, string Outcome, long First, long Last, long Revision);

public sealed partial class SessionStore
{
    // An authority crash can separate this commit from the admission receipt in
    // api-sessions.db. Keep the decision with the exact transcript boundary, never
    // with an executable copy of the input. This table is not portable.
    private static void ApiDiscardSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS api_discard_proofs(
                session_id TEXT NOT NULL REFERENCES api_managed(session_id) ON DELETE CASCADE,
                generation INTEGER NOT NULL CHECK(generation>0),
                identity TEXT NOT NULL CHECK(length(identity)=64),
                outcome TEXT NOT NULL CHECK(outcome IN ('interrupted','completed')),
                first_row INTEGER NOT NULL, last_row INTEGER NOT NULL, revision INTEGER NOT NULL,
                visible_rows INTEGER NOT NULL CHECK(visible_rows>=0),
                PRIMARY KEY(session_id,generation)
            ) STRICT, WITHOUT ROWID;
            """);
        schema.ExecuteNonQuery();
    }

    private long ExecutionTail(SqliteTransaction tx, string id, string? workspace, long? created = null)
    {
        using var read = Command(tx, """
            SELECT COALESCE((SELECT MAX(id) FROM messages WHERE session_id=s.id),0)
            FROM sessions s JOIN api_managed a ON a.session_id=s.id
            WHERE s.id=$id AND s.profile=$profile AND s.workspace IS $workspace
                AND s.archived=0 AND ($created IS NULL OR s.created=$created)
            """, ("id", id), ("profile", Profile), ("workspace", workspace), ("created", created));
        return read.ExecuteScalar() is long tail ? tail : throw Missing();
    }

    internal long ApiExecutionHead(string id, string? workspace) => Read(tx => ExecutionTail(tx, id, workspace));

    // Close only a proven API execution. This is deliberately separate from a
    // rewind: every user, assistant, tool and attachment row remains visible.
    internal ApiDiscardProof? CloseApiExecution(string id, string? workspace, long created, long generation,
        string identity, long boundary, long? nextBoundary, long? input, Func<ChatMessage, bool> matches,
        IReadOnlyDictionary<long, string> committedInputs, bool recoveryOnly) => Write(tx =>
    {
        long tail = ExecutionTail(tx, id, workspace, created);
        long end = nextBoundary ?? tail;
        if (boundary < 0 || end < boundary || end > tail || generation <= 0) throw Unverified();
        var revision = SideRevision(tx, id);
        using var census = Command(tx, """
            SELECT COUNT(*) FROM messages WHERE session_id=$id AND id>$before AND id<=$last AND visible=1
            """, ("id", id), ("before", boundary), ("last", end));
        long visible = (long)census.ExecuteScalar()!;
        using (var read = Command(tx, """
            SELECT identity,outcome,first_row,last_row,revision,visible_rows FROM api_discard_proofs
            WHERE session_id=$id AND generation=$generation
            """, ("id", id), ("generation", generation)))
        using (var row = read.ExecuteReader())
        {
            if (row.Read())
            {
                var old = new ApiDiscardProof(row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetInt64(3), row.GetInt64(4));
                if (old.Identity != identity || old.Last != end || old.Revision != revision || row.GetInt64(5) != visible ||
                    old.First != 0 && (old.First <= boundary || old.First > end || input != null && old.First != input))
                    throw Unverified();
                if (old.Outcome == "interrupted" && old.First != 0)
                {
                    using var active = Command(tx, """
                        SELECT 1 FROM messages m WHERE session_id=$id AND id BETWEEN $first AND $last AND visible=1
                            AND (active=1 OR NOT EXISTS(SELECT 1 FROM interrupted_messages i
                                WHERE i.message_id=m.id AND i.first_row=(m.id=$first))) LIMIT 1
                        """, ("id", id), ("first", old.First), ("last", old.Last));
                    if (active.ExecuteScalar() != null) throw Unverified();
                }
                return old;
            }
        }
        if (recoveryOnly) return null;

        long first = 0;
        using (var select = Command(tx, $"""
            SELECT {TranscriptColumns} FROM messages m
            WHERE m.session_id=$id AND m.id>$before AND m.id<=$end AND m.visible=1
                AND m.role NOT IN ('system','developer') ORDER BY m.id LIMIT 1
            """, ("id", id), ("before", boundary), ("end", end)))
        using (var row = select.ExecuteReader())
        {
            if (row.Read())
            {
                var stored = ReadStoredMessage(row);
                first = stored.Message.Sequence;
                if (stored.SummaryFor != null || stored.Message.Role != "user" || !matches(stored.Message))
                    throw Unverified();
            }
        }
        if (input != null && first != input) throw Unverified();
        bool completed = false;
        if (first != 0)
        {
            // A second unowned user row (or a summary covering the lost turn)
            // makes the range ambiguous. Never mask a successor or another owner.
            using (var users = Command(tx, """
                SELECT id FROM messages WHERE session_id=$id AND id>$first AND id<=$last AND role='user' AND visible=1
                """, ("id", id), ("first", first), ("last", end)))
            using (var rows = users.ExecuteReader())
                while (rows.Read())
                    if (!committedInputs.ContainsKey(rows.GetInt64(0))) throw Unverified();

            using var final = Command(tx, """
                SELECT role='assistant' AND active=1 AND is_error=0 AND summary_for IS NULL
                    AND (tool_calls IS NULL OR tool_calls='[]') AND tool_name IS NULL AND tool_call_id IS NULL
                    AND length(trim(content))>0
                FROM messages WHERE session_id=$id AND id BETWEEN $first AND $last AND visible=1 ORDER BY id DESC LIMIT 1
                """, ("id", id), ("first", first), ("last", end));
            completed = final.ExecuteScalar() is 1L;
            if (!completed)
            {
                using var summary = Command(tx, """
                    SELECT 1 FROM messages WHERE session_id=$id AND summary_for>=$first AND active=1 LIMIT 1
                    """, ("id", id), ("first", first));
                if (summary.ExecuteScalar() != null) throw Unverified();
                using var close = Command(tx, """
                    UPDATE messages SET active=0 WHERE session_id=$id AND id BETWEEN $first AND $last AND visible=1
                    """, ("id", id), ("first", first), ("last", end));
                int changed = close.ExecuteNonQuery();
                using var mark = Command(tx, """
                    INSERT INTO interrupted_messages(message_id,first_row)
                    SELECT id,id=$first FROM messages WHERE session_id=$id AND id BETWEEN $first AND $last AND visible=1
                    """, ("id", id), ("first", first), ("last", end));
                if (changed == 0 || mark.ExecuteNonQuery() != changed) throw Unverified();
            }
        }

        string outcome = completed ? "completed" : "interrupted";
        using var save = Command(tx, """
            INSERT INTO api_discard_proofs(session_id,generation,identity,outcome,first_row,last_row,revision,visible_rows)
            VALUES($id,$generation,$identity,$outcome,$first,$last,$revision,$visible)
            """, ("id", id), ("generation", generation), ("identity", identity), ("outcome", outcome),
            ("first", first), ("last", end), ("revision", revision), ("visible", visible));
        save.ExecuteNonQuery();
        return new ApiDiscardProof(identity, outcome, first, end, revision);

        static InvalidOperationException Unverified() =>
            new("This API execution cannot be attributed to an exact transcript boundary.");
    });
}
