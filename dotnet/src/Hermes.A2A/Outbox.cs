using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.A2A;

internal abstract class PeerStore : IDisposable
{
    protected readonly Lock Gate = new();
    protected readonly SqliteConnection Db;

    protected PeerStore(string home, string name)
    {
        Settings.CheckDirectory(new DirectoryInfo(home));
        using var admission = Hermes.Core.ProfileLedgerGuard.Enter(Path.Combine(home, "a2a", name + ".sqlite"));
        var folder = Directory.CreateDirectory(Path.Combine(home, "a2a"));
        Settings.CheckDirectory(folder);
        var path = Path.Combine(folder.FullName, name + ".sqlite");
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (new FileInfo(path + suffix).LinkTarget != null) throw new ArgumentException("Linked A2A database.");
        Db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 5
        }.ToString());
        Db.Open();
    }

    protected SqliteCommand Command(string sql, params (string Name, object Value)[] values)
    {
        var command = Db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }

    protected void Execute(string sql, params (string Name, object Value)[] values)
    {
        using var command = Command(sql, values);
        command.ExecuteNonQuery();
    }

    protected static string Key(params string?[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    public void Dispose() => Db.Dispose();
}

internal sealed class Outbox : PeerStore
{
    readonly string _session;
    internal Outbox(string home, string session) : base(home, "outbound")
    {
        _session = session;
        Execute("""
            CREATE TABLE IF NOT EXISTS exchanges(
              message TEXT PRIMARY KEY, owner TEXT NOT NULL, context TEXT NOT NULL, remote TEXT NOT NULL,
              sent TEXT NOT NULL, response TEXT NOT NULL DEFAULT '', state TEXT NOT NULL DEFAULT 'unconfirmed',
              created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            CREATE INDEX IF NOT EXISTS exchanges_owner ON exchanges(owner, context);
            """);
    }

    string Owner(A2aPeer peer) => Key(_session, peer.Name, peer.Url, peer.RpcUrl, peer.Tenant, peer.TokenVariable);

    internal object List(A2aPeer peer)
    {
        using var command = Command("""
            SELECT context, COUNT(*), state, MAX(rowid) as last FROM exchanges
            WHERE owner=$owner GROUP BY context ORDER BY last DESC LIMIT 20
            """, ("$owner", Owner(peer)));
        using var row = command.ExecuteReader();
        var results = new List<object>();
        while (row.Read()) results.Add(new { context_id = row.GetString(0), turns = row.GetInt32(1), state = row.GetString(2) });
        return results;
    }

    internal object Metrics(A2aPeer peer)
    {
        using var command = Command("""
            SELECT COUNT(*), COUNT(*) FILTER(WHERE response <> '') FROM exchanges WHERE owner=$owner
            """, ("$owner", Owner(peer)));
        using var row = command.ExecuteReader();
        row.Read();
        return new { attempts = row.GetInt32(0), replies = row.GetInt32(1) };
    }

    internal object Read(IReadOnlyList<A2aPeer> peers, string context, int limit)
    {
        foreach (var peer in peers)
        {
            using var command = Command("""
                SELECT sent, response, state, created FROM exchanges
                WHERE owner=$owner AND context=$context ORDER BY rowid DESC LIMIT $limit
                """, ("$owner", Owner(peer)), ("$context", context), ("$limit", limit));
            using var row = command.ExecuteReader();
            var results = new List<object>();
            while (results.Count < limit && row.Read())
            {
                var state = row.GetString(2);
                var created = row.GetString(3);
                if (row.GetString(1).Length > 0) results.Add(new { role = "agent", text = row.GetString(1), state, created });
                if (results.Count < limit) results.Add(new { role = "user", text = row.GetString(0), state, created });
            }
            if (results.Count == 0) continue;
            results.Reverse();
            return new { agent = peer.Name, context_id = context, messages = results };
        }
        throw new ArgumentException();
    }

    internal string Begin(A2aPeer peer, string? context, string id, string message, out string local)
    {
        lock (Gate)
        {
            using var transaction = Db.BeginTransaction();
            var owner = Owner(peer);
            var remote = local = context ?? Protocol.Id("ctx");
            if (context != null)
            {
                using var query = Command("""
                    SELECT remote, state FROM exchanges
                    WHERE owner=$owner AND context=$context ORDER BY rowid DESC LIMIT 1
                    """, ("$owner", owner), ("$context", local));
                query.Transaction = transaction;
                using var row = query.ExecuteReader();
                if (!row.Read() || row.GetString(1) is not (Protocol.Completed or Protocol.InputRequired))
                    throw new ArgumentException();
                remote = row.GetString(0);
            }
            using var insert = Command("""
                INSERT INTO exchanges(message,owner,context,remote,sent) VALUES($id,$owner,$context,$remote,$sent);
                DELETE FROM exchanges WHERE rowid IN (SELECT rowid FROM exchanges ORDER BY rowid DESC LIMIT -1 OFFSET 2048);
                """, ("$id", id), ("$owner", owner), ("$context", local), ("$remote", remote), ("$sent", message));
            insert.Transaction = transaction;
            insert.ExecuteNonQuery();
            transaction.Commit();
            return remote;
        }
    }

    internal void Finish(string id, string remote, string response, string state)
    {
        lock (Gate)
            Execute("UPDATE exchanges SET remote=$remote,response=$response,state=$state WHERE message=$id",
                ("$remote", remote), ("$response", response), ("$state", state), ("$id", id));
    }
}
