using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // Private clients may request a stop. Only the original execution lease can
    // charge usage, cancel the provider, publish a result or settle that request.
    internal bool RequestSideJobStop(string sessionId, string jobId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !ValidSideId(jobId)) return false;
        return Write(tx =>
        {
            if (!WorkerParent(tx, new(sessionId), active: true)) return false;
            using var select = Command(tx, """
                SELECT owner,ticket FROM side_jobs
                WHERE session_id=$id AND api=0 AND id=$job AND status=0 AND finished IS NULL
                """, ("id", sessionId), ("job", jobId));
            using (var row = select.ExecuteReader())
                if (!row.Read() || !SideJobAlive(tx, row.GetString(0), row.GetString(1))) return false;
            using var stop = Command(tx, """
                UPDATE side_jobs SET status=1
                WHERE session_id=$id AND api=0 AND id=$job AND status=0 AND finished IS NULL
                """, ("id", sessionId), ("job", jobId));
            return stop.ExecuteNonQuery() == 1;
        });
    }

    // The provider can outlive a cancelled receipt and even its host. The supervisor
    // keeps the named ticket alive until the call exits. A process exit releases it.
    // Probe tickets inside the admission transaction so simultaneous clients cannot
    // both spend a newly released slot. A running receipt and its ticket count once.
    private bool SideExecutionAvailable(SqliteTransaction tx, string id, bool api)
    {
        using var select = Command(tx, "SELECT ticket FROM side_executions WHERE session_id=$id AND api=$api",
            ("id", id), ("api", api));
        var expired = new List<string>();
        using (var row = select.ExecuteReader())
            while (row.Read())
                if (!LifetimeActive(tx, row.GetString(0), MarkerKind.Execution)) expired.Add(row.GetString(0));
        foreach (var ticket in expired) DropSideExecution(tx, id, api, ticket);
        using var count = Command(tx, """
            SELECT COUNT(*) FROM (
                SELECT ticket FROM side_jobs WHERE session_id=$id AND api=$api AND finished IS NULL
                UNION SELECT ticket FROM side_executions WHERE session_id=$id AND api=$api
            )
            """, ("id", id), ("api", api));
        return (long)count.ExecuteScalar()! < (api ? 1 : SideJobLimit);
    }

    private static void DropSideExecution(SqliteTransaction tx, string id, bool api, string ticket)
    {
        using var drop = Command(tx, "DELETE FROM side_executions WHERE session_id=$id AND api=$api AND ticket=$ticket",
            ("id", id), ("api", api), ("ticket", ticket));
        drop.ExecuteNonQuery();
    }
}
