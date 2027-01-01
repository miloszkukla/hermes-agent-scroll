using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    /// <summary>
    /// Private, newest first. An incomplete receipt cannot be resumed. Unconfirmed
    /// requests may have reached their provider and null usage is never a measured zero.
    /// </summary>
    public IReadOnlyList<MixtureReceipt> Mixtures(string id, int limit = 30)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        return Read(tx =>
        {
            _ = SideDestination(tx, id, false, null);
            using var select = Command(tx, """
                WITH recent AS MATERIALIZED (
                    SELECT id,started,status,finished,advisors,rowid AS sequence FROM mixture_runs
                    WHERE session_id=$id ORDER BY started DESC,rowid DESC LIMIT $limit
                )
                SELECT r.id,r.started,r.status,r.finished,r.advisors,q.position,q.route_id,q.origin,q.model,
                    q.started,q.status,q.input,q.output,q.cached
                FROM recent r LEFT JOIN mixture_requests q ON q.run_id=r.id
                ORDER BY r.started DESC,r.sequence DESC,q.position
                """, ("id", id), ("limit", limit));
            using var row = select.ExecuteReader();
            var runs = new List<MixtureReceipt>();
            bool more = row.Read();
            while (more)
            {
                string run = row.GetString(0);
                int advisors = row.GetInt32(4);
                var calls = new List<MixtureRequestReceipt>();
                runs.Add(new(run, id, Utc(row.GetInt64(1)), row.IsDBNull(3) ? null : Utc(row.GetInt64(3)),
                    (MixtureStatus)row.GetInt32(2), calls.AsReadOnly()));
                do
                {
                    if (!row.IsDBNull(5))
                    {
                        int index = row.GetInt32(5);
                        var usage = row.IsDBNull(11) ? null : new TokenUsage(row.GetInt64(11), row.GetInt64(12), row.GetInt64(13));
                        calls.Add(new(index, index == advisors, row.GetString(6), row.GetString(7), row.GetString(8),
                            Utc(row.GetInt64(9)), (MixtureRequestStatus)row.GetInt32(10), usage));
                    }
                    more = row.Read();
                } while (more && row.GetString(0) == run);
            }
            return runs.AsReadOnly();
        });
    }

    // The existing usage_by_day rows already include these requests. This is
    // an attribution view of the same ledger, never an extra charge.
    private (long Unknown, IReadOnlyList<MixtureRouteUsage> Routes) MixtureUsage(SqliteTransaction tx,
        DateOnly? from, DateOnly? through, bool countsOnly, string? sessionId)
    {
        using var select = Command(tx, """
            SELECT CASE WHEN $counts THEN '' ELSE q.route_id END,
                CASE WHEN $counts THEN '' ELSE q.origin END,
                CASE WHEN $counts THEN '' ELSE q.model END,
                COUNT(*),COUNT(*)-COUNT(q.input),
                COALESCE(SUM(q.input),0),COALESCE(SUM(q.output),0),COALESCE(SUM(q.cached),0)
            FROM mixture_requests q JOIN mixture_runs r ON r.id=q.run_id JOIN sessions s ON s.id=r.session_id
            WHERE s.profile=$profile AND ($id IS NULL OR s.id=$id) AND q.started/$ticks BETWEEN $from AND $through
            GROUP BY 1,2,3 ORDER BY 2,3,1
            """, ("profile", Profile), ("id", sessionId), ("counts", countsOnly), ("ticks", TimeSpan.TicksPerDay),
            ("from", from?.DayNumber ?? 0), ("through", through?.DayNumber ?? DateOnly.MaxValue.DayNumber));
        using var row = select.ExecuteReader();
        var routes = new List<MixtureRouteUsage>();
        long unknown = 0;
        while (row.Read())
        {
            unknown = checked(unknown + row.GetInt64(4));
            if (!countsOnly)
                routes.Add(new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3), row.GetInt64(4),
                    new(row.GetInt64(5), row.GetInt64(6), row.GetInt64(7))));
        }
        return (unknown, routes.AsReadOnly());
    }
}
