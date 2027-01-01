namespace Hermes.Storage;

internal sealed record ApiPickerRow(string Id, string Title, string? Workspace, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, bool Pinned, bool Archived, int MessageCount, bool Named, long Revision);

// Registry membership and the workspace authorized at API creation are checked by the owner.
// This projection never reads drafts, prompts, attachments, or private conversations.
public sealed partial class SessionStore
{
    // Reject malformed cuts before the API records a durable edit intent. BranchApi repeats
    // the boundary checks under the writer lock in the transaction that creates the child.
    internal void ValidateApiBranch(string id, string? workspace, long? through) => Read(tx =>
    {
        var parent = Require(tx, id);
        if (!parent.ApiManaged || parent.Workspace != workspace || parent.Archived) throw Missing();
        CheckBranchBoundary(tx, id, through);
        using var check = Command(tx, $"""
            SELECT 1 FROM messages m WHERE m.session_id=$id AND m.visible=1{ConversationRoles}
                AND ($end IS NULL OR m.id=$end) LIMIT 1
            """, ("id", id), ("end", through));
        return check.ExecuteScalar() ?? throw new ArgumentException("Choose a visible message before branching.");
    });

    internal IReadOnlyList<ApiPickerRow> ApiPicker(string? workspace, int limit, int offset,
        string? query = null, string? title = null, string? id = null, bool latest = false,
        bool includeArchived = false) => Read(tx =>
    {
        if (limit is < 1 or > 501 || offset < 0) throw new ArgumentOutOfRangeException(nameof(limit));
        string scope = OperatingSystem.IsWindows() ? "s.workspace IS $workspace COLLATE NOCASE" : "s.workspace IS $workspace";
        string order = latest ? "s.updated DESC,s.id" : "s.pinned DESC,s.updated DESC,s.id";
        using var select = Command(tx, $"""
            SELECT s.id,s.title,s.workspace,s.created,s.updated,s.pinned,s.archived,
                (SELECT COUNT(*) FROM messages m WHERE m.session_id=s.id AND m.visible=1{ConversationRoles}),
                s.title<>'New chat' OR EXISTS(SELECT 1 FROM explicit_titles WHERE session_id=s.id),
                COALESCE((SELECT revision FROM selection_revisions WHERE session_id=s.id),0)
            FROM sessions s
            WHERE s.profile=$profile AND {scope} AND ($all=1 OR s.archived=0)
                AND EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
                AND ($id IS NULL OR s.id=$id)
                AND ($query IS NULL OR contains_literal(s.title,$query) OR contains_literal(s.id,$query))
                AND ($title IS NULL OR s.id=$title OR s.title=$title COLLATE chat_title OR
                    substr(s.title,1,length($title)+2)=($title||' #') COLLATE chat_title)
            ORDER BY {order} LIMIT $limit OFFSET $offset
            """, ("profile", Profile), ("workspace", workspace), ("all", includeArchived),
            ("id", id), ("query", query), ("title", title), ("limit", limit), ("offset", offset));
        using var row = select.ExecuteReader();
        var page = new List<ApiPickerRow>();
        while (row.Read())
            page.Add(new(row.GetString(0), row.GetString(1), Text(row, 2), Utc(row.GetInt64(3)),
                Utc(row.GetInt64(4)), row.GetBoolean(5), row.GetBoolean(6), row.GetInt32(7),
                row.GetBoolean(8), row.GetInt64(9)));
        return page;
    });
}
