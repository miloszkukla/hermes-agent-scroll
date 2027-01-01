using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    internal SessionInfo BranchPrivate(ChatSelection selected, string? title) => Write(tx =>
    {
        VerifySelection(tx, selected);
        return NamedBranch(tx, Require(tx, selected.Id), title, null, false);
    });

    // An explicit local copy of a shared chat is allowed. The reverse direction never is.
    internal SessionInfo BranchPrivate(string id, long? throughSequence, string? title) =>
        Write(tx => NamedBranch(tx, Require(tx, id), title, throughSequence, false));

    internal SessionInfo BranchApi(string id, string? expectedWorkspace, string? title = null, long? throughSequence = null) =>
        Write(tx =>
        {
            var parent = Require(tx, id);
            if (!parent.ApiManaged || parent.Workspace != expectedWorkspace) throw Missing();
            return NamedBranch(tx, parent, title, throughSequence, true);
        });

    private static void CheckBranchBoundary(SqliteTransaction tx, string id, long? through)
    {
        if (through is long sequence) CheckBoundary(tx, id, sequence, active: false);
        CheckPromptBoundary(tx, id, through ?? long.MaxValue, activeOnly: false, includeTarget: true);
    }

    private SessionInfo NamedBranch(SqliteTransaction tx, SessionInfo source, string? title, long? through, bool apiManaged)
    {
        if (source.Archived) throw new InvalidOperationException("Restore the conversation before branching.");
        CheckBranchBoundary(tx, source.Id, through);
        using var check = Command(tx, $"""
            SELECT 1 FROM messages m WHERE m.session_id=$id AND m.visible=1{ConversationRoles}
                AND ($end IS NULL OR m.id=$end) LIMIT 1
            """, ("id", source.Id), ("end", through));
        if (check.ExecuteScalar() == null)
            throw new InvalidOperationException("Start a conversation before creating a branch.");

        // API name conflicts are evaluated by the server against its own registry, never
        // against another client's or a scheduler's unrelated API-managed conversations.
        string name = title == null ? BranchTitle(tx, source.Title, apiManaged, source.Workspace)
            : apiManaged ? ValidateTitle(title) : AvailableTitle(tx, title);
        var child = InsertSession(tx, name, source.Workspace, source.Model, source.Id, apiManaged: apiManaged);
        MarkTitle(tx, child.Id);
        if (!apiManaged && !source.ApiManaged && Route(tx, source.Id) is { } route)
            Bind(tx, child.Id, route);
        CloneReplay(tx, source.Id, child.Id, through);
        return Require(tx, child.Id);
    }

    private static void CloneReplay(SqliteTransaction tx, string id, string copy, long? through)
    {
        // Compact() orders a summary by the visible row it replaces. Allocate fresh IDs
        // under the writer lock and translate those anchors without decoding attachments.
        // For a cut inside a compacted range, replay the partial range verbatim instead
        // of including a summary derived from messages beyond the selected boundary.
        using var clone = Command(tx, """
            WITH mapping AS MATERIALIZED (
                SELECT m.id AS original, row_number() OVER (ORDER BY coalesce(m.summary_for,m.id),m.id) +
                    (SELECT seq FROM sqlite_sequence WHERE name='messages') AS assigned
                FROM messages m WHERE m.session_id=$id AND coalesce(m.summary_for,m.id)<=$end
            ), handoff AS (
                SELECT coalesce(max(coalesce(summary_for,id)) FILTER (WHERE coalesce(summary_for,id)<=$end),0) AS previous,
                       max(coalesce(summary_for,id))>$end AS omitted
                FROM messages WHERE session_id=$id AND visible=0
            )
            INSERT INTO messages(id,session_id,role,content,timestamp,tool_calls,tool_call_id,tool_name,
                                is_error,attachments,reasoning,active,visible,summary_for)
            SELECT own.assigned,$copy,m.role,m.content,m.timestamp,m.tool_calls,m.tool_call_id,m.tool_name,
                   m.is_error,m.attachments,m.reasoning,
                   CASE WHEN EXISTS(SELECT 1 FROM interrupted_messages WHERE message_id=m.id) THEN 0
                        WHEN handoff.omitted AND m.visible AND m.id>handoff.previous THEN 1 ELSE m.active END,
                   m.visible,CASE WHEN m.summary_for=0 THEN 0
                       WHEN m.summary_for IS NOT NULL THEN coalesce(anchor.assigned,own.assigned) END
            FROM mapping own JOIN messages m ON m.id=own.original
            LEFT JOIN mapping anchor ON anchor.original=m.summary_for CROSS JOIN handoff
            ORDER BY own.assigned
            """, ("id", id), ("copy", copy), ("end", through ?? long.MaxValue));
        clone.ExecuteNonQuery();
        CopyMixturePrompts(tx, id, copy);
        CopyInterruptedMessages(tx, id, copy);
    }
}
