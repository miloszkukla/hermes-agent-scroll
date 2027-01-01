using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private string _workerOwner = Guid.NewGuid().ToString("N");
    private LifetimeLease? _workerLifetime;

    private void EnsureWorkerLifetime(SqliteTransaction tx)
    {
        if (_workerLifetime == null)
            _workerLifetime = CreateLifetime(tx, _workerOwner, MarkerKind.Owner);
        else
        {
            _workerLifetime.Recheck();
            using var check = Command(tx, "SELECT 1 FROM lifetime_markers WHERE token=$owner AND kind=$kind AND stamp=$stamp",
                ("owner", _workerOwner), ("kind", (int)MarkerKind.Owner), ("stamp", _workerLifetime.Stamp));
            if (check.ExecuteScalar() == null) throw new IOException("The local operation registration changed.");
        }
    }

    internal int InterruptWorkers(string id) => InterruptOrphans(new(id));

    internal int InterruptApiWorkers(string id, string? expectedWorkspace) =>
        InterruptOrphans(new(id, true, expectedWorkspace));

    private int InterruptOrphans(WorkerScope scope) =>
        Write(tx => WorkerParent(tx, scope) ? RecoverWorkers(tx, scope.Parent) : 0);

    private int RecoverWorkers(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, """
            SELECT DISTINCT owner FROM worker_outcomes WHERE session_id=$id AND status=0
            """, ("id", id));
        var inactive = new List<string>();
        using (var rows = select.ExecuteReader())
        {
            while (rows.Read())
            {
                string owner = rows.GetString(0);
                if (!LifetimeActive(tx, owner, MarkerKind.Owner)) inactive.Add(owner);
            }
        }
        int count = 0;
        foreach (var owner in inactive)
        {
            using var finish = Command(tx, """
                UPDATE worker_outcomes SET status=$interrupted,finished=$now,owner=NULL
                WHERE session_id=$id AND status=0 AND owner=$owner
                """, ("id", id), ("owner", owner), ("interrupted", (int)WorkerStatus.Interrupted),
                ("now", DateTimeOffset.UtcNow.UtcTicks));
            count += finish.ExecuteNonQuery();
        }
        if (count != 0) TrimWorkers(tx, id);
        return count;
    }
}
