using System.Text;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record ProjectCount(string Workspace, int Count);
public sealed record ConversationRow(string Id, string Title, DateTimeOffset Updated, bool Pinned, string? Snippet, bool ApiManaged = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public long? UnreadSequence { get; init; }
}

public sealed partial class SessionStore
{
    /// <summary>Group this profile's saved conversations by project, with an empty name for unassigned chats.</summary>
    public IReadOnlyList<ProjectCount> Projects(bool archived = false) => Read(tx =>
    {
        using var cmd = Command(tx, """
            SELECT COALESCE(workspace,''), COUNT(*) FROM sessions
            WHERE profile=$profile AND archived=$archived
            GROUP BY COALESCE(workspace,'') ORDER BY MAX(updated) DESC, 1
            """, ("profile", Profile), ("archived", archived));
        using var reader = cmd.ExecuteReader();
        var rows = new List<ProjectCount>();
        while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetInt32(1)));
        return rows;
    });

    /// <summary>Sidebar search ranks entire sessions, so one long transcript cannot crowd out other hits.</summary>
    public IReadOnlyList<ConversationRow> Browse(string query = "", string? workspace = null, bool archived = false,
        int limit = 500) => Read(tx => Browse(tx, query, workspace, archived, limit));

    /// <summary>Filter member folders before search and ranking. Project and chat archives are independent.</summary>
    public IReadOnlyList<ConversationRow> BrowseProject(string id, string query = "", bool archived = false,
        int limit = 500) => Read(tx => Browse(tx, query, null, archived, limit, RequireProject(tx, id).Id));

    private IReadOnlyList<ConversationRow> Browse(SqliteTransaction tx, string query, string? workspace, bool archived,
        int limit, string? project = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var term = query.Trim();
        string restrict = "s.profile=$profile AND s.archived=$archived AND ($all OR COALESCE(s.workspace,'')=$workspace)";
        if (project != null)
            restrict += """
                 AND s.workspace IN (
                    SELECT w.workspace FROM (
                        SELECT DISTINCT workspace FROM sessions
                        WHERE profile=$profile AND archived=$archived AND workspace IS NOT NULL AND instr(workspace,char(0))=0
                    ) w WHERE EXISTS (
                        SELECT 1 FROM project_folders f WHERE f.project_id=$project AND within_project(w.workspace,f.path)
                    )
                )
                """;
        bool indexed = !term.Contains('\0') && term.EnumerateRunes().Skip(2).Any();
        string matches = indexed ? "m.id IN (SELECT rowid FROM messages_fts WHERE messages_fts MATCH $phrase)"
            : "contains_literal(m.content, $query)";
        string sql = term.Length == 0 ? $"""
            SELECT s.id, s.title, s.updated, s.pinned, NULL,
                EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id),
                (SELECT message_id FROM unread_completions WHERE session_id=s.id) FROM sessions s
            WHERE {restrict} ORDER BY s.pinned DESC, s.updated DESC, s.id LIMIT $limit
            """ : $"""
            WITH hits AS MATERIALIZED (
                SELECT m.session_id, MAX(m.id) AS last_id FROM messages m
                JOIN sessions s ON m.session_id=s.id
                WHERE {restrict} AND m.visible=1 AND m.role NOT IN ('system','developer') AND {matches}
                GROUP BY m.session_id
            )
            SELECT s.id, s.title, s.updated, s.pinned, COALESCE(m.content,s.title),
                EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id),
                (SELECT message_id FROM unread_completions WHERE session_id=s.id)
            FROM sessions s LEFT JOIN hits h ON s.id=h.session_id LEFT JOIN messages m ON m.id=h.last_id
            WHERE {restrict} AND (h.last_id IS NOT NULL OR contains_literal(s.title,$query))
            ORDER BY s.updated DESC, s.id LIMIT $limit
            """;
        using var cmd = Command(tx, sql, ("profile", Profile), ("archived", archived), ("all", workspace == null),
            ("workspace", workspace ?? ""), ("limit", limit));
        if (project != null) cmd.Parameters.AddWithValue("$project", project);
        if (term.Length > 0) cmd.Parameters.AddWithValue("$query", term);
        if (indexed) cmd.Parameters.AddWithValue("$phrase", "\"" + term.Replace("\"", "\"\"") + "\"");
        using var reader = cmd.ExecuteReader();
        var rows = new List<ConversationRow>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetString(1), Utc(reader.GetInt64(2)), reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : Snippet(reader.GetString(4), term), reader.GetBoolean(5))
            {
                UnreadSequence = archived || reader.GetBoolean(5) || reader.IsDBNull(6) ? null : reader.GetInt64(6)
            });
        return rows;
    }
}
