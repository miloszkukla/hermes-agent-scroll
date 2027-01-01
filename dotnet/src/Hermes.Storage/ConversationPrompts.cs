using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record PromptPolicy(bool Memory, bool Skills, bool ProjectFiles);

internal sealed record LocalPrompt(PromptPolicy Policy, long Generation, long Refreshed, string? Content)
{
    internal bool RefreshDue => Generation > Refreshed;
}

public sealed partial class SessionStore
{
    // Local to the original profile. Imports, portable backups and forks cannot opt in by copying prompt text.
    private void PromptSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS local_prompts (
                session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                prefix_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                memory INTEGER NOT NULL,
                skills INTEGER NOT NULL,
                project_files INTEGER NOT NULL,
                refreshed INTEGER NOT NULL DEFAULT 0,
                content TEXT
            ) STRICT, WITHOUT ROWID;
            """);
        schema.ExecuteNonQuery();
    }

    private void EnrollPrompt(SqliteTransaction tx, string id, long prefix, PromptPolicy policy)
    {
        if (Require(tx, id) is not { ParentId: null, ApiManaged: false, MessageCount: 2 })
            throw new InvalidOperationException("The selected conversation changed before its first turn.");
        using var enroll = Command(tx, """
            INSERT INTO local_prompts(session_id, prefix_id, memory, skills, project_files)
            VALUES($id, $prefix, $memory, $skills, $projects)
            """, ("id", id), ("prefix", prefix), ("memory", policy.Memory),
            ("skills", policy.Skills), ("projects", policy.ProjectFiles));
        enroll.ExecuteNonQuery();
    }

    // Use the physical summary row ID. A later compaction can replace the same replay position.
    private const string LatestSummary = """
        SELECT COALESCE(MAX(id),0) FROM messages WHERE session_id=$id AND active=1 AND summary_for>0
        """;

    private LocalPrompt? ReadPrompt(SqliteTransaction tx, string id, long prefix)
    {
        using var query = Command(tx, $"""
            SELECT memory, skills, project_files, ({LatestSummary}), refreshed, content
            FROM local_prompts WHERE session_id=$id AND prefix_id=$prefix
            """, ("id", id), ("prefix", prefix));
        using var row = query.ExecuteReader();
        return row.Read() ? new LocalPrompt(new(row.GetBoolean(0), row.GetBoolean(1), row.GetBoolean(2)),
            row.GetInt64(3), row.GetInt64(4), Text(row, 5)) : null;
    }

    internal void RefreshPrompt(string id, long prefix, long generation, string content) => Write(tx =>
    {
        Require(tx, id);
        using var update = Command(tx, $"""
            UPDATE local_prompts SET refreshed=$generation, content=$content
            WHERE session_id=$id AND prefix_id=$prefix AND refreshed<$generation AND ({LatestSummary})=$generation
            """, ("id", id), ("prefix", prefix), ("generation", generation), ("content", content));
        if (update.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The conversation changed while refreshing its instructions. Retry this turn.");
    });
}
