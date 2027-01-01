using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

internal sealed class LifetimeLease(string token, LifetimeFile? file, Action<string> released) : IDisposable
{
    private int _closed;
    internal string Token { get; } = token;
    internal string Stamp => file?.Stamp ?? "memory";
    internal void Recheck() => file?.Recheck();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        file?.Dispose();
        released(Token);
    }
}

public sealed partial class SessionStore
{
    private enum MarkerKind { Owner, Execution, Library }

    // One SQLite transaction holds any new lifetimes and all successful probes through
    // commit. A failed reservation never publishes a usable token to another caller.
    private sealed class MarkerTransaction
    {
        internal readonly List<LifetimeLease> Created = [];
        internal readonly Dictionary<string, LifetimeFile?> Probes = new(StringComparer.Ordinal);

        internal void Recheck()
        {
            foreach (var lease in Created) lease.Recheck();
            foreach (var file in Probes.Values) file?.Recheck();
        }
    }

    private MarkerTransaction? _markers;
    private readonly HashSet<string> _memoryLifetimes = new(StringComparer.Ordinal);

    // A competing observer can settle an abandoned row and collect its file after
    // our WAL snapshot but before our open. Retry that snapshot once. A missing
    // marker in an unchanged database must still leave the operation busy.
    private T ReadLifetimes<T>(Func<SqliteTransaction, T> operation)
    {
        if (_databasePath == null) return Read(operation);
        lock (_gate)
        {
            var snapshot = Read(tx => (Version: Version(tx), Value: operation(tx), Probes: _markers?.Probes.Keys.ToArray()));
            if (Read(Version) == snapshot.Version) return snapshot.Value;
            if (snapshot.Probes != null)
                foreach (var token in snapshot.Probes) CollectLifetimes(token);
            return Read(operation);
        }

        static long Version(SqliteTransaction tx)
        {
            using var version = Command(tx, "PRAGMA data_version");
            return (long)version.ExecuteScalar()!;
        }
    }

    private LifetimeLease CreateLifetime(SqliteTransaction tx, string token, MarkerKind kind)
    {
        var file = _databasePath == null ? null : new LifetimeFile(_databasePath, _identity, token, true, true);
        var lease = new LifetimeLease(token, file, ReleaseLifetime);
        (_markers ??= new()).Created.Add(lease);
        if (file == null) _memoryLifetimes.Add(token);
        using var insert = Command(tx, "INSERT INTO lifetime_markers(token,kind,stamp) VALUES($token,$kind,$stamp)",
            ("token", token), ("kind", (int)kind), ("stamp", lease.Stamp));
        insert.ExecuteNonQuery();
        return lease;
    }

    // Unknown or damaged registrations are busy. In particular, a marker cannot
    // be reconstructed from an old named mutex, an absent path or a copied file.
    private bool LifetimeActive(SqliteTransaction tx, string token, MarkerKind kind)
    {
        if (!ValidSideId(token)) return true;
        if (kind == MarkerKind.Owner && token == _workerOwner && _workerLifetime != null) return true;
        using var select = Command(tx, """
            SELECT stamp FROM lifetime_markers WHERE token=$token AND kind=$kind AND octet_length(stamp)<=256
            """, ("token", token), ("kind", (int)kind));
        if (select.ExecuteScalar() is not string stamp) return true;
        if (_markers?.Probes.ContainsKey(token) == true) return false;
        LifetimeFile? probe = null;
        if (_databasePath == null)
        {
            if (stamp != "memory" || _memoryLifetimes.Contains(token)) return true;
        }
        else
        {
            try { probe = new LifetimeFile(_databasePath, _identity, token, false, false, stamp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        (_markers ??= new()).Probes.Add(token, probe);
        return false;
    }

    private void CloseMarkers(bool committed, bool deferred)
    {
        var state = _markers!;
        _markers = null;
        foreach (var probe in state.Probes.Values) probe?.Dispose();
        if (!committed)
        {
            foreach (var lease in state.Created)
            {
                if (lease == _workerLifetime)
                {
                    _workerLifetime = null;
                    _workerOwner = Guid.NewGuid().ToString("N");
                }
                lease.Dispose();
            }
        }
        else if (!deferred)
        {
            foreach (var token in state.Probes.Keys) CollectLifetimes(token);
        }
    }

    private void ReleaseLifetime(string token)
    {
        lock (_gate)
        {
            _memoryLifetimes.Remove(token);
            if (!_disposed) CollectLifetimes(token);
        }
    }

    private const string Retired = """
        NOT EXISTS(SELECT 1 FROM worker_outcomes WHERE owner=$token)
        AND NOT EXISTS(SELECT 1 FROM side_jobs WHERE owner=$token)
        AND NOT EXISTS(SELECT 1 FROM side_jobs WHERE ticket=$token)
        AND NOT EXISTS(SELECT 1 FROM library_inbox WHERE ticket=$token)
        AND NOT EXISTS(SELECT 1 FROM side_executions e WHERE e.ticket=$token AND (
            NOT EXISTS(SELECT 1 FROM lifetime_markers WHERE token=$token AND kind=$execution)
            OR NOT EXISTS(SELECT 1 FROM sessions WHERE id=e.session_id AND profile=$profile)))
        """;

    // Cleanup is optional and happens only after settlement or rollback. The short
    // writer transaction prevents a sweep from racing an in-progress registration.
    private void CollectLifetimes(string? token = null, bool scan = false)
    {
        if (scan && _databasePath == null) return;
        try
        {
            if (token != null)
            {
                CollectMarker(token);
                return;
            }

            // Recover the two crash windows where a created file has no database
            // row yet or a committed removal still has a file. Ignore foreign names.
            string prefix = LifetimeFile.Prefix(_databasePath!);
            var candidates = Directory.EnumerateFiles(Path.GetDirectoryName(prefix)!,
                Path.GetFileName(prefix) + "*").Take(64);
            foreach (string path in candidates)
                if (path.StartsWith(prefix, StringComparison.Ordinal) && ValidSideId(path[prefix.Length..]))
                    CollectMarker(path[prefix.Length..]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            // A busy or replaced database must never invalidate a committed decision.
        }
    }

    private void CollectMarker(string token)
    {
        LifetimeFile? locked = null;
        try
        {
            bool removed = Write(tx =>
            {
                using var inspect = Command(tx, $"""
                    SELECT (SELECT CASE WHEN octet_length(stamp)<=256 THEN stamp ELSE '' END
                        FROM lifetime_markers WHERE token=$token) WHERE {Retired}
                    """, ("token", token), ("execution", (int)MarkerKind.Execution), ("profile", Profile));
                var stamp = inspect.ExecuteScalar();
                if (stamp == null || _memoryLifetimes.Contains(token)) return false;
                if (_databasePath != null)
                    locked = new LifetimeFile(_databasePath, _identity, token, false, true, stamp as string);
                // A cancelled receipt can finish before its provider returns. Only
                // the released ticket, independently of its owner, frees that slot.
                using var remove = Command(tx, """
                    DELETE FROM side_executions WHERE ticket=$token;
                    DELETE FROM lifetime_markers WHERE token=$token;
                    """, ("token", token));
                remove.ExecuteNonQuery();
                locked?.Recheck();
                return true;
            });
            if (removed) locked?.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Failed cleanup leaves the original for a later bounded pass.
        }
        finally { locked?.Dispose(); }
    }
}
