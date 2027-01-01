using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Hermes.Storage;
using Hermes.Tools;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Hermes.Application;

// All native creators register before opening a profile. Admission remains
// closed while a pass pins these owner stores, including their absence. SQLite
// writer reservations, not WAL snapshots, protect links in existing databases.
internal sealed class RetentionOwners : IDisposable
{
    private sealed record Source(string Name, int Application, int Version, params Link[] Links);
    private sealed record Link(string Table, string Column, string Columns, string? Where = null);
    private static readonly Link Inbox = new("routine_inbox", "session_id",
        "ordinal,run_id,routine_name,session_id,delivered_at,unread");
    private static readonly Source[] Sources =
    [
        new("routines.db", 0x48525431, 2, Inbox),
        new("api-routines.db", 0x48525431, 2, Inbox),
        new("kanban.db", 0x48424E31, 1, new Link("task_events", "detail",
            "id,task_id,kind,from_status,to_status,detail,created_at", "substr(detail,1,11)='Agent chat '")),
        new("messaging.db", 0x484D4731, 1,
            new("routes", "session", "scope,session"), new("route_history", "session", "scope,session,title,title_key,selected")),
        new("desktop-drafts.db", 0, 0, new("drafts", "chat", "scope,kind,chat,payload",
            "scope='local' COLLATE BINARY AND kind='chat' COLLATE BINARY"),
            new("draft_activity", "chat", "chat,changed", "changed>$cutoff")),
        new("api-sessions.db", 0, 0,
            new("api_sessions", "id", "id,source,request_id,signature,revision,generation,workspace"),
            new("named_resolutions", "id", "request_id,id,signature"),
            new("admissions", "session_id", "seq,id,session_id,submission_id,signature,epoch,status,outcome,generation"),
            new("input_rows", "session_id", "session_id,row_id,submission_id"),
            new("held_inputs", "session_id", "admission_id,session_id,position,payload"),
            new("edits", "session_id", "session_id,request_id,signature,result"),
            new("rewind_edits", "session_id", "operation_id,session_id,request_id,target_id,revision,generation")),
        new("api-turns.db", 0, 0,
            new("turns", "session", "id,session,created,retry,signature,snapshot"),
            new("conversations", "session", "name,session")),
        new("a2a/outbound.sqlite", 0, 0, new Link("exchanges", "owner",
            "message,owner,context,remote,sent,response,state,created"))
    ];

    private readonly FileAccessPolicy _files;
    private readonly List<SqliteConnection> _connections = [];
    private readonly List<SqliteTransaction> _transactions = [];
    private readonly HashSet<string> _protected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileAccessPolicy.FileStamp?> _paths = new(StringComparer.Ordinal);
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private int _budget = 20_000;

    private RetentionOwners(string home) => _files = new(home);

    private sealed class RoutineSidecarsChanged : IOException;

    // The routine poller can close its last connection while a fresh preview opens
    // routines.db. Retry only this sidecar race, before a decision exists. Never
    // carry over connections, protected IDs or authority from the previous pass.
    internal static string Preview(string home, string? known, Action revalidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        var baseline = LedgerIdentity(home);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var owners = Open(home, [], exclusive: false, token);
                if (known != null) owners.RequireKnown(known);
                if (baseline != owners.Identity) throw new InvalidDataException();
                owners.Check();
                return baseline;
            }
            catch (RoutineSidecarsChanged) when (attempt < 2 && elapsed.ElapsedMilliseconds < 250)
            {
                if (token.WaitHandle.WaitOne(10)) token.ThrowIfCancellationRequested();
                revalidate();
                token.ThrowIfCancellationRequested();
                if (elapsed.ElapsedMilliseconds >= 250 || LedgerIdentity(home) != baseline) throw;
            }
        }
    }

    private static string LedgerIdentity(string home)
    {
        using var snapshot = new RetentionOwners(home);
        foreach (var source in Sources)
        {
            string path = snapshot._files.Resolve(source.Name);
            snapshot._paths.Add(path, snapshot.Stamp(path));
        }
        return snapshot.Identity;
    }

    internal static RetentionOwners Open(string home, IReadOnlyList<RetentionCandidate> candidates, bool exclusive,
        CancellationToken token, DateTimeOffset cutoff = default)
    {
        var owners = new RetentionOwners(home);
        try
        {
            foreach (var source in Sources)
            {
                token.ThrowIfCancellationRequested();
                owners.Probe(source, candidates, exclusive, token, cutoff.UtcTicks);
            }
            owners.Check();
            return owners;
        }
        catch
        {
            owners.Dispose();
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    internal bool Protects(string id) => _protected.Contains(id);

    // Keep an ordered digest per physical ledger, never a path, chat ID or
    // draft. New ledgers may appear between passes. A known one cannot disappear.
    internal string Identity => string.Join(',', Sources.Select(source =>
    {
        string path = _files.Resolve(source.Name);
        if (_paths[path] is not { } stamp) return "-";
        var (birth, nanos) = FileAccessPolicy.DirectoryBirth(path);
        string key = $"{source.Name}/{stamp.Device:x16}/{stamp.Number:x16}/{birth:x16}/{nanos:x8}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }));

    internal static bool Valid(string? identity) => identity?.Split(',') is { } parts &&
        parts.Length == Sources.Length && parts[0] != "-" &&
        parts.All(item => item == "-" || item.Length == 64 && item.All(char.IsAsciiHexDigitLower));

    internal void RequireKnown(string? identity)
    {
        if (!Valid(identity) || identity!.Split(',').Zip(Identity.Split(',')).Any(pair =>
            pair.First != "-" && pair.First != pair.Second))
            throw new InvalidDataException();
    }

    private FileAccessPolicy.FileStamp? Stamp(string path)
    {
        path = _files.Resolve(path);
        return LibraryIdentity.Exists(path) ? FileAccessPolicy.Stamp(path) : null;
    }

    // Validate before SQLite can follow a sidecar, then pin after BEGIN, which
    // may create a new WAL and SHM pair. Do not silently adopt a replaced file.
    private void Probe(Source source, IReadOnlyList<RetentionCandidate> candidates, bool exclusive, CancellationToken token,
        long cutoff)
    {
        var path = _files.Resolve(source.Name);
        var before = new[] { path, path + "-wal", path + "-shm", path + "-journal" }.ToDictionary(p => p, Stamp);
        if (before[path] == null)
        {
            if (source.Name == "routines.db" || before.Values.Any(v => v != null))
                throw new InvalidDataException();
            foreach (var pair in before) _paths.Add(pair.Key, null);
            return;
        }
        if (before[path + "-journal"] != null) throw new InvalidDataException();
        if (before[path + "-shm"] != null && before[path + "-wal"] == null)
        {
            if (!exclusive && source.Name == "routines.db") throw new RoutineSidecarsChanged();
            throw new InvalidDataException();
        }
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 1,
            Mode = exclusive ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly
        }.ToString());
        _connections.Add(db);
        db.Open();
        raw.sqlite3_progress_handler(db.Handle!, 1000, _ =>
            token.IsCancellationRequested || --_budget <= 0 || _timer.ElapsedMilliseconds > 2000 ? 1 : 0, null);
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA cell_size_check=ON;";
        command.ExecuteNonQuery();
        var tx = db.BeginTransaction(deferred: !exclusive);
        _transactions.Add(tx);
        command.Transaction = tx;
        command.CommandText = "PRAGMA query_only=ON;";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT 1 FROM main.sqlite_schema WHERE lower(name) GLOB 'pragma_*' LIMIT 1";
        if (command.ExecuteScalar() != null) throw new InvalidDataException();
        command.CommandText = "SELECT application_id,user_version FROM pragma_application_id,pragma_user_version";
        using (var row = command.ExecuteReader())
            if (!row.Read() || row.GetInt32(0) != source.Application || row.GetInt32(1) != source.Version)
                throw new InvalidDataException();
        foreach (var pair in before)
        {
            var current = Stamp(pair.Key);
            if (pair.Value is { } prior && (current?.Number != prior.Number || current?.Device != prior.Device))
            {
                if (!exclusive && source.Name == "routines.db" && (pair.Key == path + "-wal" || pair.Key == path + "-shm"))
                    throw new RoutineSidecarsChanged();
                throw new InvalidDataException();
            }
            _paths.Add(pair.Key, current);
        }

        foreach (var link in source.Links)
        {
            token.ThrowIfCancellationRequested();
            command.Parameters.Clear();
            command.CommandText = $"""
                SELECT group_concat(name,',' ORDER BY cid),count(*) FILTER(WHERE hidden<>0),
                    count(*) FILTER(WHERE name='{link.Column}' AND type='TEXT')
                FROM pragma_table_xinfo('{link.Table}','main') WHERE EXISTS(
                    SELECT 1 FROM pragma_table_list WHERE schema='main' AND type='table' AND name='{link.Table}')
                """;
            using (var schema = command.ExecuteReader())
                if (!schema.Read() || schema[0] as string != link.Columns || schema.GetInt32(1) != 0 || schema.GetInt32(2) != 1)
                    throw new InvalidDataException();
            if (link.Table == "drafts")
            {
                command.CommandText = """
                    SELECT 1 FROM main.drafts NOT INDEXED WHERE typeof(scope)<>'text' OR
                        (scope='local' COLLATE BINARY AND (typeof(kind)<>'text' OR typeof(chat)<>'text' OR
                        kind NOT IN ('chat','new') OR (kind='new')<>(chat=''))) LIMIT 1
                    """;
                if (command.ExecuteScalar() != null) throw new InvalidDataException();
            }
            if (link.Table == "draft_activity")
            {
                command.CommandText = """
                    SELECT 1 FROM main.draft_activity NOT INDEXED WHERE typeof(changed)<>'integer' OR changed<=0
                        OR typeof(chat)<>'text' OR chat='' LIMIT 1
                    """;
                if (command.ExecuteScalar() != null) throw new InvalidDataException();
                command.Parameters.AddWithValue("$cutoff", cutoff);
            }
            if (link.Table == "exchanges")
            {
                // Outbound owners are hashes of session and historical peer settings.
                // A missing or changed peer configuration cannot disprove ownership.
                command.CommandText = "SELECT 1 FROM main.exchanges NOT INDEXED LIMIT 1";
                if (command.ExecuteScalar() != null) throw new InvalidDataException();
                continue;
            }
            var id = link.Table == "task_events" ? "substr(detail,12)" : link.Column;
            string parameters = string.Join(',', candidates.Select((item, index) =>
            {
                string name = "$id" + index;
                command.Parameters.AddWithValue(name, item.Id);
                return name;
            }));
            string condition = link.Where == null ? "" : $"({link.Where}) AND ";
            if (link.Table == "routine_inbox") condition = "session_id IS NOT NULL AND ";
            if (parameters.Length == 0) parameters = "NULL";
            command.CommandText = $"""
                SELECT DISTINCT CASE WHEN octet_length({id})=32 THEN {id} END
                FROM main.{link.Table} NOT INDEXED WHERE {condition}
                    ({id} COLLATE BINARY IN ({parameters}) OR typeof({link.Column})<>'text' OR
                     octet_length({id})<>32 OR length({id})<>32 OR {id} GLOB '*[^0-9a-f]*')
                """;
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if (rows[0] is not string value || !candidates.Any(item => item.Id == value))
                    throw new InvalidDataException();
                _protected.Add(value);
            }
        }
    }

    internal void Check()
    {
        foreach (var pair in _paths)
            if (Stamp(pair.Key) != pair.Value) throw new InvalidDataException();
    }

    public void Dispose()
    {
        foreach (var connection in _connections)
            if (connection.Handle is { } handle) raw.sqlite3_progress_handler(handle, 0, null, null);
        foreach (var tx in _transactions) tx.Dispose();
        foreach (var connection in _connections) connection.Dispose();
    }
}
