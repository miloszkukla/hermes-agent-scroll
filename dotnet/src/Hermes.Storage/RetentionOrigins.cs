using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // A native backup rebuilds a new database without copying this table. Binding an
    // origin to the physical store also prevents a raw database copy inheriting it.
    private string RetentionDatabase => _databasePath == null ? "memory" : $"{_identity.Device:x16}:{_identity.FileId:x16}";

    private static void RetentionSchema(SqliteTransaction tx)
    {
        const string currentTicks = "621355968000000000+CAST(unixepoch('subsec')*1000 AS INTEGER)*10000";
        using var schema = Command(tx, $"""
            CREATE TABLE IF NOT EXISTS retention_database(
                id INTEGER PRIMARY KEY CHECK(id=1), database_key TEXT NOT NULL,
                token TEXT NOT NULL CHECK(octet_length(token)=32),
                stamp TEXT NOT NULL CHECK(octet_length(stamp) BETWEEN 1 AND 256)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS retention_policies(
                profile TEXT PRIMARY KEY NOT NULL, policy TEXT NOT NULL CHECK(octet_length(policy) BETWEEN 1 AND 4096),
                revision INTEGER NOT NULL CHECK(revision>0)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS retention_origins(
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                profile TEXT NOT NULL, created INTEGER NOT NULL, database_key TEXT NOT NULL,
                origin TEXT NOT NULL CHECK(origin='local-interactive'),
                generation INTEGER NOT NULL DEFAULT 0 CHECK(generation>=0),
                archived_at INTEGER, revision INTEGER NOT NULL DEFAULT 0 CHECK(revision>=0),
                activity INTEGER NOT NULL DEFAULT 0 CHECK(activity>=0)
            ) STRICT, WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS retention_archived ON retention_origins(profile,archived_at,session_id)
                WHERE archived_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS retention_parents ON sessions(parent) WHERE parent IS NOT NULL;
            CREATE TRIGGER IF NOT EXISTS retention_session_change AFTER UPDATE ON sessions BEGIN
                UPDATE retention_origins SET revision=revision+1,
                    generation=generation+(old.archived<>new.archived),
                    activity=CASE WHEN old.archived<>new.archived THEN 0
                        WHEN old.draft IS NOT new.draft OR old.pinned<>new.pinned OR old.title IS NOT new.title
                            OR old.model IS NOT new.model OR old.workspace IS NOT new.workspace
                        THEN MAX(activity,{currentTicks}) ELSE activity END,
                    archived_at=CASE WHEN old.archived=new.archived THEN archived_at END
                WHERE session_id=old.id;
            END;
            CREATE TRIGGER IF NOT EXISTS retention_branch AFTER INSERT ON sessions WHEN new.parent IS NOT NULL BEGIN
                DELETE FROM retention_origins WHERE session_id=new.parent;
            END;
            CREATE TRIGGER IF NOT EXISTS retention_reparent AFTER UPDATE OF parent,profile ON sessions
                WHEN new.parent IS NOT old.parent OR new.profile<>old.profile BEGIN
                DELETE FROM retention_origins WHERE session_id IN (old.id,old.parent,new.parent);
            END;
            CREATE TRIGGER IF NOT EXISTS retention_shared AFTER INSERT ON api_managed BEGIN
                DELETE FROM retention_origins WHERE session_id=new.session_id;
            END;
            """);
        schema.ExecuteNonQuery();

        // Even a same-length edit followed by an undo must invalidate a reviewed
        // archive. The first archive starts tracking these independent writes.
        foreach (string table in new[] { "messages", "session_routes", "queued_inputs", "local_prompts", "usage_by_day" })
        foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            string affected = operation switch
            {
                "INSERT" => "=new.session_id",
                "DELETE" => "=old.session_id",
                _ => " IN (old.session_id,new.session_id)"
            };
            using var trigger = Command(tx, $"""
                CREATE TRIGGER IF NOT EXISTS retention_{table}_{operation} AFTER {operation} ON {table} BEGIN
                    UPDATE retention_origins SET revision=revision+1,activity=MAX(activity,{currentTicks})
                    WHERE session_id{affected} AND archived_at IS NOT NULL;
                END;
                """);
            trigger.ExecuteNonQuery();
        }
    }

    // Only the two fresh interactive creation paths call this in their insert transaction.
    // Opening a chat or picking an existing name must never infer an origin for old data.
    private void RecordInteractive(SqliteTransaction tx, SessionInfo created)
    {
        if (!RetentionReady(tx)) return;
        using var insert = Command(tx, """
            INSERT INTO retention_origins(session_id,profile,created,database_key,origin)
            VALUES($id,$profile,$created,$database,'local-interactive')
            """, ("id", created.Id), ("profile", Profile), ("created", created.CreatedAt.UtcTicks), ("database", RetentionDatabase));
        insert.ExecuteNonQuery();
    }

    internal void VisitArchived(string? opened, string? previous, string? saved, DateTimeOffset now)
    {
        if (_retentionToken == null || opened == null && previous == null && saved == null) return;
        Write(tx =>
        {
            // A visit affects retention only. Never change conversation order, infer an
            // interactive origin or make an implicitly archived chat eligible.
            using var visit = Command(tx, """
                UPDATE retention_origins SET activity=MAX(activity,$now),revision=revision+1
                WHERE profile=$profile AND session_id IN ($opened,$previous,$saved)
                    AND database_key=$database AND archived_at IS NOT NULL
                """, ("now", now.UtcTicks), ("profile", Profile), ("opened", opened), ("previous", previous),
                ("saved", saved), ("database", RetentionDatabase));
            visit.ExecuteNonQuery();
        });
    }

    internal void ArchiveInteractive(string id, bool archived) => Write(tx => ArchiveInteractive(tx, id, archived));

    private void ArchiveInteractive(SqliteTransaction tx, string id, bool archived)
    {
        var current = Require(tx, id);
        if (current.Archived == archived) return;
        using var update = Command(tx, "UPDATE sessions SET archived=$archived WHERE id=$id AND profile=$profile",
            ("archived", archived), ("id", id), ("profile", Profile));
        if (update.ExecuteNonQuery() != 1) throw Missing();
        if (!archived || !RetentionReady(tx)) return;

        // The trigger invalidates every earlier stamp, including for old writers.
        // Only a new, explicit interactive transition can set a positive stamp.
        using var mark = Command(tx, """
            UPDATE retention_origins SET archived_at=$now
            WHERE session_id=$id AND profile=$profile AND created=$created AND database_key=$database
                AND origin='local-interactive' AND generation>0
            """, ("id", id), ("profile", Profile), ("created", current.CreatedAt.UtcTicks),
            ("database", RetentionDatabase), ("now", DateTimeOffset.UtcNow.UtcTicks));
        mark.ExecuteNonQuery();
    }
}
