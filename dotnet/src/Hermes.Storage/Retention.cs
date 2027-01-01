using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

/// <summary>One read-only preview. Only the issuing store can verify it for a single deletion.</summary>
internal sealed class RetentionCandidate(string id, DateTimeOffset archivedAt, DateTimeOffset updatedAt,
    long archiveGeneration, int messageCount, long storedBytes)
{
    public string Id { get; } = id;
    public DateTimeOffset ArchivedAt { get; } = archivedAt;
    public DateTimeOffset UpdatedAt { get; } = updatedAt;
    public long ArchiveGeneration { get; } = archiveGeneration;
    public int MessageCount { get; } = messageCount;
    public long StoredBytes { get; } = storedBytes;
}

public sealed partial class SessionStore
{
    private sealed record RetentionStamp(long Since, long Through, long Created, long Revision, long PolicyRevision);
    private readonly ConditionalWeakTable<RetentionCandidate, RetentionStamp> _retentionReviews = new();

    // Keep every durable operation and receipt even when terminal. A completed
    // tool call can be the only copy of a plan, decision or task result. Include
    // hidden/compacted rows in that check, and reject unfinished conversations.
    private const string RetentionQuery = """
        SELECT s.id,r.archived_at,MAX(s.updated,r.activity),r.generation,s.created,r.revision,
            (SELECT COUNT(*) FROM messages WHERE session_id=s.id AND visible=1),
            (SELECT COALESCE(SUM(octet_length(content) + COALESCE(octet_length(attachments),0)
                + COALESCE(octet_length(reasoning),0) + COALESCE(octet_length(tool_calls),0)),0)
                FROM messages WHERE session_id=s.id)
        FROM retention_origins r JOIN sessions s ON s.id=r.session_id
        WHERE r.profile=$profile AND r.database_key=$database AND r.origin='local-interactive'
            AND s.profile=r.profile AND s.created=r.created AND s.created>0
            AND r.archived_at>$since AND r.archived_at<=$through AND r.generation>0
            AND r.activity<=$through
            AND s.updated BETWEEN s.created AND r.archived_at AND s.updated<=$through
            AND s.archived=1 AND s.pinned=0 AND octet_length(s.draft)=0 AND s.parent IS NULL
            AND NOT EXISTS(SELECT 1 FROM sessions WHERE parent=s.id)
            AND NOT EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM transfer_offers WHERE session_id=s.id
                AND expires>621355968000000000+CAST(unixepoch('subsec')*1000 AS INTEGER)*10000)
            AND NOT EXISTS(SELECT 1 FROM api_rewinds WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM api_side_admissions WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM queued_inputs WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM session_goals WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM session_loops WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM worker_outcomes WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM mixture_runs WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM messages m JOIN mixture_prompts p ON p.message_id=m.id WHERE m.session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM side_jobs WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM side_executions WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM library_inbox WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM file_recovery WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM legacy_lifetimes WHERE parent=s.id)
            AND NOT EXISTS(SELECT 1 FROM review_progress WHERE session_id=s.id)
            AND NOT EXISTS(SELECT 1 FROM messages WHERE session_id=s.id AND (
                timestamp>r.archived_at OR role NOT IN ('system','developer','user','assistant')
                OR tool_calls IS NOT NULL AND tool_calls<>'[]' OR tool_call_id IS NOT NULL
                OR tool_name IS NOT NULL OR is_error<>0))
            AND (NOT EXISTS(SELECT 1 FROM messages WHERE session_id=s.id) OR
                (SELECT role FROM messages WHERE session_id=s.id AND visible=1 ORDER BY id DESC LIMIT 1)='assistant')
        """;

    internal IReadOnlyList<RetentionCandidate> ReviewRetention(DateTimeOffset archivedThrough,
        int limit = 100, CancellationToken token = default, DateTimeOffset? archivedAfter = null)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        if (archivedThrough > DateTimeOffset.UtcNow) throw new ArgumentOutOfRangeException(nameof(archivedThrough));
        long since = archivedAfter?.UtcTicks ?? 0;
        long through = archivedThrough.UtcTicks;
        return ReadTranscript(token, tx =>
        {
            var result = new List<RetentionCandidate>();
            if (!RetentionReady(tx)) return result.AsReadOnly();
            var policy = Policy(tx);
            using var query = Command(tx, RetentionQuery + " ORDER BY r.archived_at,r.session_id LIMIT $limit",
                ("profile", Profile), ("database", RetentionDatabase), ("since", since), ("through", through), ("limit", limit));
            using var row = query.ExecuteReader();
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                var item = new RetentionCandidate(row.GetString(0), Utc(row.GetInt64(1)), Utc(row.GetInt64(2)),
                    row.GetInt64(3), row.GetInt32(6), row.GetInt64(7));
                _retentionReviews.Add(item, new(since, through, row.GetInt64(4), row.GetInt64(5), policy.Revision));
                result.Add(item);
            }
            return result.AsReadOnly();
        });
    }

    // The application holds the individual session and draft guards throughout.
    // It must confirm the same active, approved policy here, without re-entering SQLite.
    internal bool TryDeleteRetained(RetentionCandidate reviewed, Func<bool> stillApproved, CancellationToken token = default,
        string? requiredPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(stillApproved);
        token.ThrowIfCancellationRequested();
        if (requiredPolicy == null || !_retentionReviews.TryGetValue(reviewed, out var stamp) || stamp.Since <= 0) return false;
        return Write(tx =>
        {
            token.ThrowIfCancellationRequested();
            if (!RetentionAlone(tx) || Policy(tx) != (requiredPolicy, stamp.PolicyRevision)) return false;
            using (var query = Command(tx, RetentionQuery + " AND r.session_id=$id",
                ("profile", Profile), ("database", RetentionDatabase), ("since", stamp.Since),
                ("through", stamp.Through), ("id", reviewed.Id)))
            using (var row = query.ExecuteReader())
            {
                if (!row.Read() || row.GetInt64(1) != reviewed.ArchivedAt.UtcTicks || row.GetInt64(2) != reviewed.UpdatedAt.UtcTicks
                    || row.GetInt64(3) != reviewed.ArchiveGeneration || row.GetInt64(4) != stamp.Created
                    || row.GetInt64(5) != stamp.Revision || row.GetInt32(6) != reviewed.MessageCount
                    || row.GetInt64(7) != reviewed.StoredBytes) return false;
            }
            token.ThrowIfCancellationRequested();
            if (!stillApproved() || !RetentionReady(tx)) return false;
            token.ThrowIfCancellationRequested();
            using var delete = Command(tx, "DELETE FROM sessions WHERE id=$id AND profile=$profile AND archived=1",
                ("id", reviewed.Id), ("profile", Profile));
            if (delete.ExecuteNonQuery() != 1) throw Missing();
            token.ThrowIfCancellationRequested();
            return true;
        });
    }
}
