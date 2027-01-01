using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // Native append and compaction operations advance the physical tail. A writer replacing existing
    // payloads could preserve both the tail and a truncated preview. Pin these exceptional changes per chat,
    // without hashing attachments or charging every normal append, archive or hidden summary deletion.
    private static void PromptRevisionSchema(SqliteTransaction tx)
    {
        const string bump = """
            INSERT INTO prompt_revisions(session_id,revision) VALUES(old.session_id,1)
            ON CONFLICT(session_id) DO UPDATE SET revision=revision+1;
            """;
        using var schema = Command(tx, $"""
            CREATE TABLE IF NOT EXISTS prompt_revisions (
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                revision INTEGER NOT NULL
            ) STRICT, WITHOUT ROWID;
            CREATE TRIGGER IF NOT EXISTS prompt_edit
            AFTER UPDATE OF session_id,id,role,content,timestamp,tool_calls,tool_call_id,tool_name,
                is_error,attachments,reasoning,visible,summary_for ON messages BEGIN
                {bump}
            END;
            CREATE TRIGGER IF NOT EXISTS prompt_delete AFTER DELETE ON messages
            WHEN old.visible=1 AND EXISTS(SELECT 1 FROM sessions WHERE id=old.session_id)
                AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=old.session_id) BEGIN
                {bump}
            END;
            CREATE TRIGGER IF NOT EXISTS prompt_replace BEFORE INSERT ON messages
            WHEN new.id>0 AND EXISTS(SELECT 1 FROM messages WHERE id=new.id) BEGIN
                INSERT INTO prompt_revisions(session_id,revision) SELECT session_id,1 FROM messages WHERE id=new.id
                ON CONFLICT(session_id) DO UPDATE SET revision=revision+1;
            END;
            """);
        schema.ExecuteNonQuery();
    }
}
