using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public enum WorkerStatus { Running, Completed, Failed, Cancelled, Interrupted, Incomplete }

/// <summary>One read-only child of an approved batch. Number is one-based. Only successful findings can carry text.</summary>
public sealed record WorkerOutcome(string Id, string SessionId, string BatchId, int Number, bool Background,
    WorkerStatus Status, string? Summary, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt)
{
    public override string ToString() => $"Worker {Number} ({Status})";
}

public sealed partial class SessionStore
{
    private const int ActiveWorkerLimit = 8, WorkerHistoryLimit = 50;
    private readonly record struct WorkerScope(string Parent, bool Api = false, string? Workspace = null);

    // Independent of the transcript and never fed to a provider. Deleting a parent prompt (API rewind)
    // removes its reports in the same commit, even if a late completion races the cut.
    private static void WorkerSchema(SqliteTransaction tx)
    {
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS worker_outcomes (
                seq INTEGER PRIMARY KEY,
                id TEXT NOT NULL UNIQUE CHECK(length(id)=32),
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                parent_prompt INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                batch_id TEXT NOT NULL CHECK(length(batch_id)=32),
                number INTEGER NOT NULL CHECK(number BETWEEN 1 AND 8),
                background INTEGER NOT NULL CHECK(background IN (0,1)),
                status INTEGER NOT NULL CHECK(status BETWEEN 0 AND 5),
                owner TEXT CHECK(length(owner)=32),
                summary TEXT CHECK(length(summary)<=8000 AND instr(summary, char(0))=0),
                started INTEGER NOT NULL,
                finished INTEGER,
                CHECK((status=0)=(owner IS NOT NULL)),
                CHECK((status=0)=(finished IS NULL)),
                CHECK(summary IS NULL OR status=1),
                UNIQUE(batch_id,number)
            ) STRICT;
            CREATE INDEX IF NOT EXISTS worker_parent ON worker_outcomes(session_id,status,seq DESC);
            CREATE INDEX IF NOT EXISTS worker_anchor ON worker_outcomes(parent_prompt);
            CREATE TRIGGER IF NOT EXISTS revoke_api_workers AFTER UPDATE OF workspace ON sessions
                WHEN old.workspace IS NOT new.workspace AND EXISTS(SELECT 1 FROM api_managed WHERE session_id=old.id)
            BEGIN
                DELETE FROM worker_outcomes WHERE session_id=old.id;
            END;
            """);
        schema.ExecuteNonQuery();
    }

    private bool WorkerParent(SqliteTransaction tx, WorkerScope scope, bool active = false)
    {
        using var query = Command(tx, """
            SELECT 1 FROM sessions s WHERE s.id=$id AND s.profile=$profile AND ($active=0 OR s.archived=0)
                AND EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)=$api
                AND ($api=0 OR s.workspace IS $workspace)
            """, ("id", scope.Parent), ("profile", Profile), ("api", scope.Api),
            ("workspace", scope.Workspace), ("active", active));
        return query.ExecuteScalar() != null;
    }

    public IReadOnlyList<WorkerOutcome> Workers(string id) => ReadWorkers(new(id), null);

    public WorkerOutcome? Worker(string id, string workerId) =>
        Guid.TryParseExact(workerId, "N", out _) ? ReadWorkers(new(id), workerId).SingleOrDefault() : null;

    // A gateway owner checks its own registry and explicit delegation permission first.
    internal IReadOnlyList<WorkerOutcome> ApiWorkers(string id, string? expectedWorkspace) =>
        ReadWorkers(new(id, true, expectedWorkspace), null);

    internal WorkerOutcome? ApiWorker(string id, string? expectedWorkspace, string workerId) =>
        Guid.TryParseExact(workerId, "N", out _) ? ReadWorkers(new(id, true, expectedWorkspace), workerId).SingleOrDefault() : null;

    private IReadOnlyList<WorkerOutcome> ReadWorkers(WorkerScope scope, string? workerId) => Read(tx =>
    {
        var items = new List<WorkerOutcome>();
        if (!WorkerParent(tx, scope)) return items;
        using var query = Command(tx, """
            SELECT id,batch_id,number,background,status,summary,started,finished,owner
            FROM worker_outcomes WHERE session_id=$id AND ($worker IS NULL OR id=$worker)
                AND (summary IS NULL OR octet_length(summary)<=32000)
            ORDER BY (status=0) DESC,started DESC,batch_id,number LIMIT $max
            """, ("id", scope.Parent), ("worker", workerId), ("max", ActiveWorkerLimit + WorkerHistoryLimit));
        using var row = query.ExecuteReader();
        // Admission allows only one live owner per parent. Probe once so a peer exiting
        // halfway through this snapshot cannot split a batch into two different states.
        bool? alive = null;
        while (row.Read())
        {
            var status = (WorkerStatus)row.GetInt32(4);
            if (status == WorkerStatus.Running && !(alive ??= WorkerAlive(row.GetString(8))))
                status = WorkerStatus.Interrupted;
            items.Add(new(row.GetString(0), scope.Parent, row.GetString(1), row.GetInt32(2), row.GetBoolean(3), status,
                Text(row, 5), Utc(row.GetInt64(6)), row.IsDBNull(7) ? null : Utc(row.GetInt64(7))));
        }
        return items;
    });

    internal IReadOnlyList<WorkerOutcome> StartWorkers(string id, int count, bool background = false) =>
        StartBatch(new(id), count, background);

    internal IReadOnlyList<WorkerOutcome> StartApiWorkers(string id, string? expectedWorkspace, int count,
        bool background = false) => StartBatch(new(id, true, expectedWorkspace), count, background);

    // Called after approval, with the parent turn lease held. Batch registration precedes all child calls.
    private IReadOnlyList<WorkerOutcome> StartBatch(WorkerScope scope, int count, bool background) => Write(tx =>
    {
        if (count is < 1 or > ActiveWorkerLimit) throw new ArgumentOutOfRangeException(nameof(count));
        if (!WorkerParent(tx, scope, active: true)) throw Missing();
        using var parent = Command(tx, """
            SELECT id FROM messages WHERE session_id=$id AND visible=1 AND role='user' ORDER BY id DESC LIMIT 1
            """, ("id", scope.Parent));
        if (parent.ExecuteScalar() is not long anchor)
            throw new InvalidOperationException("A worker must belong to a saved parent prompt.");
        RecoverWorkers(tx, scope.Parent);
        using var active = Command(tx, """
            SELECT COUNT(*),COUNT(*) FILTER(WHERE owner<>$owner)
            FROM worker_outcomes WHERE session_id=$id AND status=0
            """, ("id", scope.Parent), ("owner", _workerOwner));
        using (var row = active.ExecuteReader())
        {
            row.Read();
            if (row.GetInt64(1) != 0 || row.GetInt64(0) + count > ActiveWorkerLimit)
                throw new InvalidOperationException("This chat already has active workers. Wait before starting more.");
        }

        _workerLifetime ??= new Mutex(false, WorkerName(_workerOwner), WorkerOptions);
        var batch = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var items = new WorkerOutcome[count];
        for (int i = 0; i < count; i++)
        {
            string worker = Guid.NewGuid().ToString("N");
            using var insert = Command(tx, """
                INSERT INTO worker_outcomes(id,session_id,parent_prompt,batch_id,number,background,status,owner,started)
                VALUES($worker,$id,$anchor,$batch,$number,$background,0,$owner,$now)
                """, ("worker", worker), ("id", scope.Parent), ("anchor", anchor), ("batch", batch),
                ("number", i + 1), ("background", background), ("owner", _workerOwner), ("now", now.UtcTicks));
            insert.ExecuteNonQuery();
            items[i] = new(worker, scope.Parent, batch, i + 1, background, WorkerStatus.Running, null, now, null);
        }
        return items;
    });

    internal bool FinishWorker(string id, string workerId, WorkerStatus status, string? summary = null,
        IEnumerable<string>? knownSecrets = null) =>
        FinishChild(new(id), workerId, status, summary, knownSecrets);

    internal bool FinishApiWorker(string id, string? expectedWorkspace, string workerId, WorkerStatus status,
        string? summary = null, IEnumerable<string>? knownSecrets = null) =>
        FinishChild(new(id, true, expectedWorkspace), workerId, status, summary, knownSecrets);

    private bool FinishChild(WorkerScope scope, string workerId, WorkerStatus status, string? summary,
        IEnumerable<string>? knownSecrets)
    {
        if (status is < WorkerStatus.Completed or > WorkerStatus.Incomplete)
            throw new ArgumentOutOfRangeException(nameof(status));
        string? report = status == WorkerStatus.Completed ? WorkerSummary.Clean(summary, knownSecrets) : null;
        return Write(tx =>
        {
            if (!WorkerParent(tx, scope)) return false;
            using var finish = Command(tx, """
                UPDATE worker_outcomes SET status=$status,summary=$summary,owner=NULL,finished=$now
                WHERE session_id=$id AND id=$worker AND owner=$owner AND status=0
                """, ("status", (int)status), ("summary", report), ("now", DateTimeOffset.UtcNow.UtcTicks),
                ("id", scope.Parent), ("worker", workerId), ("owner", _workerOwner));
            if (finish.ExecuteNonQuery() != 1) return false;
            TrimWorkers(tx, scope.Parent);
            return true;
        });
    }

    private static void TrimWorkers(SqliteTransaction tx, string id)
    {
        using var trim = Command(tx, """
            DELETE FROM worker_outcomes WHERE seq IN (
                SELECT seq FROM worker_outcomes WHERE session_id=$id AND status<>0
                ORDER BY finished DESC,seq DESC LIMIT -1 OFFSET $keep
            )
            """, ("id", id), ("keep", WorkerHistoryLimit));
        trim.ExecuteNonQuery();
    }
}
