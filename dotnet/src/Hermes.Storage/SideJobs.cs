using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public enum SideJobKind { Background, Review }

public enum SideJobStatus { Running, Stopping, Completed, Failed, Cancelled, Interrupted, Incomplete }

public sealed record SideJobReceipt(string Id, string SessionId, SideJobKind Kind, SideJobStatus Status, string Model,
    string? Summary, TokenUsage Usage, long Requests, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt)
{
    public override string ToString() => $"{Kind} ({Status})";
}

// An observable receipt or a stale process ID cannot authorize updates. The per-task ticket
// and per-store lifetime are both required. Neither is returned by a public query.
internal sealed class SideJobLease(SessionStore owner, SideJobReceipt initial, bool api) : IDisposable
{
    private readonly Lock _gate = new();
    private SideJobReceipt _receipt = initial;
    private LifetimeLease? _lifetime;

    internal string Id => Receipt.Id;
    internal SideJobReceipt Receipt => Volatile.Read(ref _receipt);
    internal bool Api { get; } = api;
    internal string Ticket { get; } = Guid.NewGuid().ToString("N");

    internal void Activate(LifetimeLease lifetime) => _lifetime = lifetime;

    internal bool Check(SessionStore source, Func<SideJobReceipt, bool> read)
    {
        lock (_gate)
            return ReferenceEquals(owner, source) && _lifetime != null && read(_receipt);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _lifetime?.Dispose();
            _lifetime = null;
        }
    }

    internal bool Change(SessionStore source, Func<SideJobReceipt, SideJobReceipt?> commit, bool retainExecution = false)
    {
        if (!ReferenceEquals(owner, source)) return false;
        lock (_gate)
        {
            if (_lifetime == null || _receipt.FinishedAt != null || commit(_receipt) is not { } next) return false;
            Volatile.Write(ref _receipt, next);
            if (next.FinishedAt != null && !retainExecution) Dispose();
            return true;
        }
    }
}

public sealed partial class SessionStore
{
    private const int SideJobLimit = 2, SideJobHistory = 50;

    private static void SideJobSchema(SqliteTransaction tx)
    {
        // A server nonce is not the prompt. Keep it after pruning so an old operation can never
        // authorize another run. API reservations cannot contain findings, even by mistake.
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS api_side_admissions (
                session_id TEXT NOT NULL REFERENCES api_managed(session_id) ON DELETE CASCADE,
                nonce TEXT NOT NULL CHECK(length(nonce)=32),
                PRIMARY KEY(session_id,nonce)
            ) STRICT, WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS side_jobs (
                seq INTEGER PRIMARY KEY,
                id TEXT NOT NULL UNIQUE CHECK(length(id)=32),
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                api INTEGER NOT NULL CHECK(api IN (0,1)),
                kind INTEGER NOT NULL CHECK(kind IN (0,1)),
                status INTEGER NOT NULL CHECK(status BETWEEN 0 AND 6),
                model TEXT NOT NULL CHECK(octet_length(model)<=2048),
                summary TEXT CHECK(octet_length(summary)<=32768 AND instr(summary,char(0))=0),
                input_tokens INTEGER NOT NULL DEFAULT 0 CHECK(input_tokens>=0),
                output_tokens INTEGER NOT NULL DEFAULT 0 CHECK(output_tokens>=0),
                cached_tokens INTEGER NOT NULL DEFAULT 0 CHECK(cached_tokens>=0),
                requests INTEGER NOT NULL DEFAULT 0 CHECK(requests>=0),
                started INTEGER NOT NULL,
                finished INTEGER,
                owner TEXT CHECK(length(owner)=32),
                ticket TEXT CHECK(length(ticket)=32),
                CHECK((status<2)=(owner IS NOT NULL)),
                CHECK((status<2)=(ticket IS NOT NULL)),
                CHECK((status<2)=(finished IS NULL)),
                CHECK(summary IS NULL OR (api=0 AND status=2))
            ) STRICT;
            CREATE INDEX IF NOT EXISTS side_job_parent ON side_jobs(session_id,api,finished DESC,seq DESC);
            CREATE TABLE IF NOT EXISTS side_executions (
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                api INTEGER NOT NULL CHECK(api IN (0,1)),
                ticket TEXT NOT NULL CHECK(length(ticket)=32),
                PRIMARY KEY(session_id,api,ticket)
            ) STRICT, WITHOUT ROWID;
            CREATE TRIGGER IF NOT EXISTS stop_archived_side_jobs AFTER UPDATE OF archived ON sessions
                WHEN new.archived=1 BEGIN
                UPDATE side_jobs SET status=1 WHERE session_id=new.id AND status=0;
            END;
            CREATE TRIGGER IF NOT EXISTS revoke_api_side_jobs AFTER UPDATE OF workspace ON sessions
                WHEN old.workspace IS NOT new.workspace BEGIN
                DELETE FROM side_jobs WHERE session_id=old.id AND api=1;
            END;
            CREATE TRIGGER IF NOT EXISTS drop_api_side_jobs AFTER DELETE ON api_managed BEGIN
                DELETE FROM side_jobs WHERE session_id=old.session_id AND api=1;
            END;
            CREATE TRIGGER IF NOT EXISTS drop_private_side_jobs AFTER INSERT ON api_managed BEGIN
                DELETE FROM side_jobs WHERE session_id=new.session_id AND api=0;
            END;
            """);
        schema.ExecuteNonQuery();
    }

    /// <summary>Active jobs first, then the latest terminal receipts. Results never enter model replay.</summary>
    public IReadOnlyList<SideJobReceipt> SideJobs(string id) => ReadSideJobs(id, null);

    // Permission reviews need only the execution state, never the job results
    // or a write that recovers an interrupted owner's receipts.
    internal bool HasActivePrivateJob(string id) => ReadLifetimes(tx =>
    {
        using var select = Command(tx, """
            SELECT owner,ticket FROM side_jobs WHERE session_id=$id AND api=0 AND finished IS NULL
            """, ("id", id));
        using var row = select.ExecuteReader();
        while (row.Read())
            if (SideJobAlive(tx, row.GetString(0), row.GetString(1))) return true;
        return false;
    });

    public SideJobReceipt? SideJob(string id, string jobId) =>
        ValidSideId(jobId) ? ReadSideJobs(id, jobId).SingleOrDefault() : null;

    private static bool ValidSideId(string value) =>
        Guid.TryParseExact(value, "N", out var guid) && guid != Guid.Empty && guid.ToString("N") == value;

    private IReadOnlyList<SideJobReceipt> ReadSideJobs(string id, string? jobId)
    {
        // Ordinary polling is read-only. Recheck a lost owner under the writer lock so a
        // different task finishing at the same time cannot be overwritten by recovery.
        return ReadLifetimes(tx => Select(tx, false)) ?? Write(tx => Select(tx, true))!;

        IReadOnlyList<SideJobReceipt>? Select(SqliteTransaction tx, bool repair)
        {
            if (!WorkerParent(tx, new(id))) return [];
            if (repair) RecoverSideJobs(tx, id, false);
            using var select = Command(tx, """
                SELECT id,kind,status,model,summary,input_tokens,output_tokens,cached_tokens,requests,started,finished,owner,ticket
                FROM side_jobs WHERE session_id=$id AND api=0 AND ($job IS NULL OR id=$job)
                ORDER BY (finished IS NULL) DESC,seq DESC LIMIT $limit
                """, ("id", id), ("job", jobId), ("limit", SideJobLimit + SideJobHistory));
            using var row = select.ExecuteReader();
            var items = new List<SideJobReceipt>();
            while (row.Read())
            {
                if (!repair && row.IsDBNull(10) && !SideJobAlive(tx, row.GetString(11), row.GetString(12))) return null;
                items.Add(new(row.GetString(0), id, (SideJobKind)row.GetInt32(1), (SideJobStatus)row.GetInt32(2),
                    row.GetString(3), Text(row, 4), new(row.GetInt64(5), row.GetInt64(6), row.GetInt64(7)),
                    row.GetInt64(8), Utc(row.GetInt64(9)), row.IsDBNull(10) ? null : Utc(row.GetInt64(10))));
            }
            return items.AsReadOnly();
        }
    }

    // The host may have abandoned one task after a failed final write while a sibling is
    // still generating. Only loss of the store lifetime interrupts all that store's jobs.
    private bool SideJobAlive(SqliteTransaction tx, string owner, string ticket)
    {
        // Check both even if a process died so settlement can collect both original files.
        bool attached = LifetimeActive(tx, owner, MarkerKind.Owner);
        bool executing = LifetimeActive(tx, ticket, MarkerKind.Execution);
        return attached && executing;
    }

    private void RecoverSideJobs(SqliteTransaction tx, string id, bool api)
    {
        using var probe = Command(tx, """
            SELECT owner,ticket FROM side_jobs WHERE session_id=$id AND api=$api AND finished IS NULL
            """, ("id", id), ("api", api));
        var dead = new List<(string Owner, string Ticket)>();
        using (var row = probe.ExecuteReader())
            while (row.Read())
                if (!SideJobAlive(tx, row.GetString(0), row.GetString(1))) dead.Add((row.GetString(0), row.GetString(1)));
        foreach (var (owner, ticket) in dead)
        {
            using var recover = Command(tx, """
                UPDATE side_jobs SET status=$interrupted,finished=max(started,$now),owner=NULL,ticket=NULL,
                    seq=(SELECT max(seq)+1 FROM side_jobs)
                WHERE session_id=$id AND api=$api AND owner=$owner AND ticket=$ticket AND finished IS NULL
                """, ("id", id), ("api", api), ("owner", owner), ("ticket", ticket), ("now", DateTimeOffset.UtcNow.UtcTicks),
                ("interrupted", (int)SideJobStatus.Interrupted));
            recover.ExecuteNonQuery();
        }
        if (dead.Count != 0) TrimSideJobs(tx, id, api);
    }

    private static void TrimSideJobs(SqliteTransaction tx, string id, bool api)
    {
        using var trim = Command(tx, """
            DELETE FROM side_jobs WHERE seq IN (
                SELECT seq FROM side_jobs WHERE session_id=$id AND api=$api AND finished IS NOT NULL
                ORDER BY seq DESC LIMIT -1 OFFSET $keep)
            """, ("id", id), ("api", api), ("keep", api ? 0 : SideJobHistory));
        trim.ExecuteNonQuery();
    }
}
