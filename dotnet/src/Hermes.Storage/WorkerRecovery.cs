using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // One random lifetime marker per store that starts children. Holding the handle, without
    // acquiring the mutex, works across async continuations and ends with Dispose or process exit.
    // Reopening never transfers ownership. No timeouts can mistake a slow worker for a dead one.
    private readonly string _workerOwner = Guid.NewGuid().ToString("N");
    private Mutex? _workerLifetime;

    private static NamedWaitHandleOptions WorkerOptions => new() { CurrentUserOnly = true, CurrentSessionOnly = false };
    private static string WorkerName(string owner) => $"Hermes.Worker.{owner}";

    private bool WorkerAlive(string owner)
    {
        if (owner == _workerOwner) return _workerLifetime != null;
        if (!Guid.TryParseExact(owner, "N", out _)) throw new InvalidDataException("Invalid worker owner.");
        try
        {
            if (!Mutex.TryOpenExisting(WorkerName(owner), WorkerOptions, out var peer)) return false;
            peer.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An uninspectable peer is not evidence that the peer stopped.
            return true;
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
                if (!WorkerAlive(owner)) inactive.Add(owner);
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
