using System.Text;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed record ChatSelection(SessionStore Owner, string Id, string Title, string? Workspace, string? Model,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool Pinned, string? Parent, bool ExplicitTitle,
    long Revision, int MessageCount, long Tail, long PromptRevision, SessionRoute? Route);

public sealed partial class SessionStore
{
    private static ArgumentException AmbiguousSession() =>
        new("Multiple private chats match. Use a longer ID or choose one from the displayed list.");

    private ChatSelection? CapturePrivate(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, $"""
            SELECT s.title,s.workspace,s.model,s.created,s.updated,s.pinned,s.parent,
                EXISTS(SELECT 1 FROM explicit_titles WHERE session_id=s.id),
                COALESCE((SELECT revision FROM selection_revisions WHERE session_id=s.id),0),
                (SELECT count(*) FROM messages WHERE session_id=s.id AND visible=1)
            FROM sessions s WHERE {PrivateScope} AND s.archived=0 AND s.id=$id
            """, ("profile", Profile), ("id", id));
        using var row = select.ExecuteReader();
        return !row.Read() ? null : new(this, id, row.GetString(0), Text(row, 1), Text(row, 2),
            Utc(row.GetInt64(3)), Utc(row.GetInt64(4)), row.GetBoolean(5), Text(row, 6), row.GetBoolean(7),
            row.GetInt64(8), row.GetInt32(9), AutomationTail(tx, id), SideRevision(tx, id), Route(tx, id));
    }

    private void VerifySelection(SqliteTransaction tx, ChatSelection selected)
    {
        if (!ReferenceEquals(this, selected.Owner) || CapturePrivate(tx, selected.Id) != selected)
            throw new InvalidOperationException("The selected conversation changed. Refresh the list and choose again.");
    }

    internal SessionInfo OpenPrivate(ChatSelection selected) => Read(tx =>
    {
        VerifySelection(tx, selected);
        return Require(tx, selected.Id);
    });

    internal ChatSelection SelectPrivate(string target, bool titleOnly = false, bool idOnly = false, bool exact = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        return Read(tx =>
        {
            // A missing full ID must never redirect to a different chat named after it.
            if (!titleOnly && Guid.TryParseExact(target, "N", out var guid))
                return CapturePrivate(tx, guid.ToString("N")) ?? throw Missing();
            if (exact) throw Missing();
            using var select = Command(tx, $"""
                SELECT s.id FROM sessions s WHERE {PrivateScope} AND s.archived=0 AND
                    (($title=1 AND {Named} AND s.title=$target COLLATE chat_title)
                     OR ($prefix=1 AND instr(s.id,lower($target))=1)) LIMIT 2
                """, ("profile", Profile), ("title", !idOnly), ("prefix", !titleOnly), ("target", target));
            using var row = select.ExecuteReader();
            if (!row.Read()) throw Missing();
            string id = row.GetString(0);
            if (row.Read()) throw AmbiguousSession();
            return CapturePrivate(tx, id) ?? throw Missing();
        });
    }

    // Only IDs, titles and selection guards leave this lookup. Do not fetch drafts, tool
    // arguments, attachments, queued input or hidden replay text for an unselected chat.
    internal IReadOnlyList<ChatSelection> BrowsePrivate(string query, int limit, int offset,
        string? workspace, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length > 256 || query.Contains('\0')) throw new ArgumentException("Search for up to 256 characters.");
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        string term = query.Trim();
        bool indexed = term.EnumerateRunes().Skip(2).Any();
        bool shortScan = !indexed && term.Length != 0;
        return ReadTranscript<IReadOnlyList<ChatSelection>>(token, tx =>
        {
            string filter = indexed ? $"""
                AND (contains_literal(s.title,$term) OR instr(s.id,lower($term))=1 OR s.id IN (
                    SELECT m.session_id FROM messages m JOIN messages_fts ON messages_fts.rowid=m.id
                    WHERE messages_fts MATCH $phrase AND m.visible=1{ConversationRoles}))
                """ : "";
            using var select = Command(tx, $"""
                SELECT s.id,s.title FROM sessions s
                WHERE {PrivateScope} AND s.archived=0
                    AND ($workspace IS NULL OR coalesce(s.workspace,'')=$workspace) {filter}
                ORDER BY s.updated DESC,s.id LIMIT $limit OFFSET $offset
                """, ("profile", Profile), ("workspace", workspace), ("limit", shortScan ? -1 : limit),
                ("offset", shortScan ? 0 : offset));
            if (indexed)
            {
                select.Parameters.AddWithValue("$term", term);
                select.Parameters.AddWithValue("$phrase", "\"" + term.Replace("\"", "\"\"") + "\"");
            }
            using var row = select.ExecuteReader();
            var items = new List<ChatSelection>(limit);
            while (items.Count < limit && row.Read())
            {
                token.ThrowIfCancellationRequested();
                string id = row.GetString(0);
                if (shortScan)
                {
                    if (!id.StartsWith(term, StringComparison.OrdinalIgnoreCase) &&
                        !row.GetString(1).Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !ContainsVisibleText(tx, id, term, token)) continue;
                    if (offset > 0) { offset--; continue; }
                }
                items.Add(CapturePrivate(tx, id) ?? throw Missing());
            }
            return items.AsReadOnly();
        });
    }

    private static bool ContainsVisibleText(SqliteTransaction tx, string id, string term, CancellationToken token)
    {
        // Trigram FTS cannot answer one- and two-character queries. Stream larger rows.
        using var select = Command(tx, $"""
            SELECT m.id,CASE WHEN octet_length(m.content)<=4096 THEN m.content END
            FROM messages m WHERE m.session_id=$id AND m.visible=1{ConversationRoles} ORDER BY m.id DESC
            """, ("id", id));
        using var row = select.ExecuteReader();
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            if (row.IsDBNull(1) ? SearchLargeBody(tx, row.GetInt64(0), term, token) != null :
                row.GetString(1).Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
