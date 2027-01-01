using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

/// <summary>Profile-local counts for v1 operations whose old owners cannot be verified.</summary>
public sealed class LegacyOperationReview
{
    internal sealed record Entry(int Kind, string Parent, string Id, string Owner, string Ticket, int Status, bool Api);
    internal SessionStore Source { get; }
    internal IReadOnlyList<Entry> Entries { get; }

    internal LegacyOperationReview(SessionStore source, List<Entry> entries)
    {
        Source = source;
        Entries = entries.AsReadOnly();
        Workers = entries.Count(row => row.Kind == 0);
        SideJobs = entries.Count(row => row.Kind == 1);
        ExecutionSlots = entries.Count(row => row.Kind == 2);
        LibraryClaims = entries.Count(row => row.Kind == 3);
    }

    public int Workers { get; }
    public int SideJobs { get; }
    public int ExecutionSlots { get; }
    public int LibraryClaims { get; }
    public int Total => Entries.Count;
}

public sealed partial class SessionStore
{
    private const string OperationReferences = """
        SELECT 0 kind,s.profile,w.session_id parent,w.id item,w.owner,'' ticket,w.status,0 api
        FROM worker_outcomes w JOIN sessions s ON s.id=w.session_id WHERE w.owner IS NOT NULL
        UNION ALL
        SELECT 1,s.profile,j.session_id,j.id,j.owner,j.ticket,j.status,j.api
        FROM side_jobs j JOIN sessions s ON s.id=j.session_id WHERE j.owner IS NOT NULL
        UNION ALL
        SELECT 2,s.profile,e.session_id,e.ticket,'',e.ticket,0,e.api
        FROM side_executions e JOIN sessions s ON s.id=e.session_id
        UNION ALL
        SELECT 3,profile,session_id,id,'',ticket,status,0 FROM library_inbox WHERE status=1
        """;

    private static void LifetimeSchema(SqliteTransaction tx, bool upgrade)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS lifetime_markers(
                token TEXT PRIMARY KEY NOT NULL CHECK(length(token)=32),
                kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 2),
                stamp TEXT NOT NULL CHECK(octet_length(stamp)<=256)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS legacy_lifetimes(
                kind INTEGER NOT NULL, profile TEXT NOT NULL, parent TEXT NOT NULL,
                item TEXT NOT NULL, owner TEXT NOT NULL, ticket TEXT NOT NULL,
                PRIMARY KEY(kind,profile,parent,item)
            ) STRICT, WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS worker_owner ON worker_outcomes(owner) WHERE owner IS NOT NULL;
            CREATE INDEX IF NOT EXISTS side_owner ON side_jobs(owner) WHERE owner IS NOT NULL;
            CREATE INDEX IF NOT EXISTS side_ticket ON side_jobs(ticket) WHERE ticket IS NOT NULL;
            CREATE INDEX IF NOT EXISTS execution_ticket ON side_executions(ticket);
            CREATE INDEX IF NOT EXISTS library_ticket ON library_inbox(ticket) WHERE ticket IS NOT NULL;
            """);
        schema.ExecuteNonQuery();

        // v1 clients reject v2 on open. An already-open connection must not reserve,
        // settle or recover these operations using its process-local mutex namespace.
        Fence("worker_start", "INSERT ON worker_outcomes", "new.owner IS NOT NULL");
        Fence("worker_end", "UPDATE OF owner ON worker_outcomes", "old.owner IS NOT NULL");
        Fence("side_start", "INSERT ON side_jobs", "new.owner IS NOT NULL");
        Fence("side_end", "UPDATE OF owner ON side_jobs", "old.owner IS NOT NULL");
        Fence("execution_start", "INSERT ON side_executions", "1");
        Fence("execution_end", "DELETE ON side_executions", "1");
        Fence("library_claim", "UPDATE OF status ON library_inbox", "old.status=1 OR new.status=1");

        if (upgrade)
        {
            // Capture the exact v1 rows once. Damage to a newer registration can
            // never turn that entry into a manually releasable legacy operation.
            using var capture = Command(tx, $"""
                INSERT INTO legacy_lifetimes
                SELECT kind,profile,parent,item,owner,ticket FROM ({OperationReferences})
                """);
            capture.ExecuteNonQuery();
        }

        void Fence(string name, string operation, string condition)
        {
            using var trigger = Command(tx, $"""
                CREATE TRIGGER IF NOT EXISTS lifetime_{name} BEFORE {operation}
                WHEN ({condition}) AND NOT EXISTS(SELECT 1 FROM pragma_function_list WHERE name='hermes_lifetime_v2')
                BEGIN SELECT RAISE(ABORT,'Close all Hermes clients and reopen with the current version.'); END;
                """);
            trigger.ExecuteNonQuery();
        }
    }

    public LegacyOperationReview ReviewLegacyOperations() => Read(ReadLegacyOperations);

    private LegacyOperationReview ReadLegacyOperations(SqliteTransaction tx)
    {
        using var query = Command(tx, $"""
            SELECT kind,parent,item,owner,ticket,status,api FROM ({OperationReferences})
            JOIN legacy_lifetimes USING(kind,profile,parent,item,owner,ticket)
            WHERE profile=$profile ORDER BY kind,parent,item
            """, ("profile", Profile));
        using var row = query.ExecuteReader();
        var entries = new List<LegacyOperationReview.Entry>();
        while (row.Read())
            entries.Add(new(row.GetInt32(0), row.GetString(1), row.GetString(2), row.GetString(3),
                row.GetString(4), row.GetInt32(5), row.GetBoolean(6)));
        return new(this, entries);
    }

    /// <summary>Explicit quiescent upgrade only. All clients running v1 must have exited.</summary>
    public int InterruptLegacyOperations(LegacyOperationReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        return Write(tx =>
        {
            if (!ReferenceEquals(review.Source, this) || !ReadLegacyOperations(tx).Entries.SequenceEqual(review.Entries))
                throw new InvalidOperationException("The legacy operations changed. Review them again.");
            foreach (var row in review.Entries)
            {
                string sql = row.Kind switch
                {
                    0 => """
                        UPDATE worker_outcomes SET status=$interrupted,finished=max(started,$now),owner=NULL
                        WHERE id=$id AND session_id=$parent AND owner=$owner AND status=0
                        """,
                    1 => """
                        UPDATE side_jobs SET status=$interrupted,finished=max(started,$now),owner=NULL,ticket=NULL,
                            seq=(SELECT max(seq)+1 FROM side_jobs)
                        WHERE id=$id AND session_id=$parent AND owner=$owner AND ticket=$ticket AND status=$prior
                        """,
                    2 => "DELETE FROM side_executions WHERE session_id=$parent AND ticket=$ticket AND api=$api",
                    _ => """
                        UPDATE library_inbox SET status=2,ticket=NULL,updated=max(updated+1,$now)
                        WHERE id=$id AND session_id=$parent AND profile=$profile AND status=1 AND ticket=$ticket
                        """
                };
                using var change = Command(tx, sql, ("id", row.Id), ("parent", row.Parent), ("owner", row.Owner),
                    ("ticket", row.Ticket), ("profile", Profile), ("prior", row.Status), ("api", row.Api),
                    ("now", DateTimeOffset.UtcNow.UtcTicks), ("interrupted", row.Kind == 0
                        ? (int)WorkerStatus.Interrupted : (int)SideJobStatus.Interrupted));
                if (change.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("A legacy operation changed. Review the current state.");
                if (row.Kind == 0) TrimWorkers(tx, row.Parent);
                if (row.Kind == 1) TrimSideJobs(tx, row.Parent, row.Api);
            }
            using var clear = Command(tx, "DELETE FROM legacy_lifetimes WHERE profile=$profile", ("profile", Profile));
            clear.ExecuteNonQuery();
            return review.Total;
        });
    }
}
