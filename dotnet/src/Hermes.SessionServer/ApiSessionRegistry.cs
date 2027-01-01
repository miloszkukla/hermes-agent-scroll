using Hermes.Application;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer;

/// <summary>
/// The sessions the local API created in this profile. Possession of an API token does
/// not confer access to other chats, even if a desktop and a server use the same profile.
/// </summary>
public sealed partial class ApiSessionRegistry : IDisposable
{
    readonly AgentHost _host;
    readonly SqliteConnection _db;
    readonly FileStream _lease;
    internal AgentHost Host => _host;
    internal Lock Gate { get; } = new();
    public string ProfileId { get; }
    internal long Epoch { get; }

    public ApiSessionRegistry(AgentHost host)
    {
        _host = host;
        var path = Path.Combine(host.Profile.Home, "api-sessions.db");
        using var admission = Hermes.Core.ProfileLedgerGuard.Enter(path);
        if (new FileInfo(path).LinkTarget != null)
            throw new IOException("The API session registry cannot be a symbolic link.");
        _lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            _db.Open();
            using (var erase = Command("PRAGMA secure_delete=ON")) erase.ExecuteNonQuery();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            // A restart never repeats work whose admission outlived its worker. Retain the
            // original receipt, so retrying the submission id can only report uncertainty.
            using var schema = Command("""
                CREATE TABLE IF NOT EXISTS authority(
                    id TEXT PRIMARY KEY, epoch INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS api_sessions(
                    id TEXT PRIMARY KEY, source TEXT NOT NULL, request_id TEXT UNIQUE,
                    signature TEXT, revision INTEGER NOT NULL DEFAULT 0, generation INTEGER NOT NULL DEFAULT 0,
                    workspace TEXT
                );
                CREATE TABLE IF NOT EXISTS named_resolutions(
                    request_id TEXT PRIMARY KEY, id TEXT NOT NULL REFERENCES api_sessions(id) ON DELETE CASCADE,
                    signature TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS admissions(
                    seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT UNIQUE NOT NULL,
                    session_id TEXT NOT NULL REFERENCES api_sessions(id) ON DELETE CASCADE,
                    submission_id TEXT NOT NULL, signature TEXT NOT NULL, epoch INTEGER NOT NULL,
                    status TEXT NOT NULL, outcome TEXT, generation INTEGER, UNIQUE(session_id,submission_id)
                );
                CREATE INDEX IF NOT EXISTS unresolved_admissions ON admissions(session_id,seq)
                    WHERE status IN ('started','unknown');
                CREATE TABLE IF NOT EXISTS steer_evidence(
                    admission_id TEXT PRIMARY KEY REFERENCES admissions(id) ON DELETE CASCADE,
                    evidence TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS execution_roots(
                    session_id TEXT NOT NULL REFERENCES api_sessions(id) ON DELETE CASCADE,
                    generation INTEGER NOT NULL, admission_id TEXT NOT NULL UNIQUE REFERENCES admissions(id) ON DELETE CASCADE,
                    created INTEGER NOT NULL, boundary INTEGER NOT NULL, prompt_hash TEXT NOT NULL,
                    PRIMARY KEY(session_id,generation)
                );
                CREATE TABLE IF NOT EXISTS resolved_admissions(
                    admission_id TEXT PRIMARY KEY REFERENCES admissions(id) ON DELETE CASCADE,
                    generation INTEGER NOT NULL, proof TEXT NOT NULL, outcome TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS input_rows(
                    session_id TEXT NOT NULL REFERENCES api_sessions(id) ON DELETE CASCADE,
                    row_id INTEGER NOT NULL, submission_id TEXT NOT NULL,
                    PRIMARY KEY(session_id,row_id)
                );
                CREATE TABLE IF NOT EXISTS held_inputs(
                    admission_id TEXT PRIMARY KEY REFERENCES admissions(id) ON DELETE CASCADE,
                    session_id TEXT NOT NULL REFERENCES api_sessions(id) ON DELETE CASCADE,
                    position INTEGER NOT NULL, payload BLOB NOT NULL,
                    UNIQUE(session_id,position)
                );
                DROP TRIGGER IF EXISTS retire_held_input;
                CREATE TRIGGER retire_held_input AFTER UPDATE OF status ON admissions
                WHEN NEW.status IN ('terminal','unknown')
                BEGIN
                    DELETE FROM held_inputs WHERE admission_id=NEW.id;
                END;
                CREATE TRIGGER IF NOT EXISTS retire_saved_input AFTER INSERT ON input_rows
                BEGIN
                    DELETE FROM held_inputs WHERE admission_id=(
                        SELECT id FROM admissions WHERE session_id=NEW.session_id AND submission_id=NEW.submission_id);
                END;
                CREATE TABLE IF NOT EXISTS edits(
                    session_id TEXT NOT NULL REFERENCES api_sessions(id) ON DELETE CASCADE,
                    request_id TEXT NOT NULL, signature TEXT NOT NULL, result TEXT,
                    PRIMARY KEY(session_id,request_id)
                );
                CREATE TABLE IF NOT EXISTS rewind_edits(
                    operation_id TEXT PRIMARY KEY, session_id TEXT NOT NULL, request_id TEXT NOT NULL,
                    target_id INTEGER NOT NULL, revision INTEGER NOT NULL, generation INTEGER NOT NULL,
                    UNIQUE(session_id,request_id),
                    FOREIGN KEY(session_id,request_id) REFERENCES edits(session_id,request_id) ON DELETE CASCADE
                );
                INSERT INTO authority SELECT $id,0 WHERE NOT EXISTS(SELECT 1 FROM authority);
                UPDATE authority SET epoch=epoch+1;
                UPDATE admissions SET status='unknown' WHERE status='started'
                    OR (status='queued' AND NOT EXISTS(SELECT 1 FROM held_inputs WHERE admission_id=admissions.id));
                UPDATE admissions SET epoch=(SELECT epoch FROM authority) WHERE status='queued';
                SELECT id,epoch FROM authority;
                """, ("id", "dotnet-" + Guid.NewGuid().ToString("N")));
            using var result = schema.ExecuteReader();
            if (!result.Read()) throw new InvalidDataException("Missing session authority.");
            ProfileId = result.GetString(0);
            Epoch = result.GetInt64(1);
            result.Close();
            RecoverRewinds();
            RecoverDiscards();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    SqliteCommand Command(string sql, params (string Key, object? Value)[] parameters)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (key, value) in parameters)
            cmd.Parameters.AddWithValue("$" + key, value ?? DBNull.Value);
        return cmd;
    }

    public SessionInfo Create(string? title = null, string? model = null) =>
        Create(title, model, null, "api", null, null);

    /// <summary>Bind the new API chat to this scheduled attempt. Branches never inherit the binding.</summary>
    public SessionInfo CreateJob(string title, string runId)
    {
        if (!Guid.TryParseExact(runId, "N", out var id) || id == Guid.Empty || id.ToString("N") != runId)
            throw new ArgumentException("Expected a native job run ID.", nameof(runId));
        lock (Gate)
        {
            using var check = Command("SELECT 1 FROM api_sessions WHERE source='cron' AND signature=$run", ("run", runId));
            if (check.ExecuteScalar() != null) throw new InvalidOperationException("The job run already has a chat.");
            return Create(title, null, null, "cron", null, runId);
        }
    }

    public string? JobRunId(string sessionId)
    {
        lock (Gate)
        {
            using var select = Command("""
                SELECT signature FROM api_sessions
                WHERE id=$id AND source='cron' AND workspace IS NULL AND request_id IS NULL
                """, ("id", sessionId));
            return select.ExecuteScalar() is string run && Get(sessionId) is { Workspace: null } ? run : null;
        }
    }

    internal SessionInfo Create(string? title, string? model, string? workspace, string source,
        string? requestId, string? signature)
    {
        lock (Gate)
        {
            if (PriorCreation(requestId, signature) is { } prior) return prior;
            return Add(_host.Store.Create(title, workspace, model ?? _host.Settings.Model, apiManaged: true), source, requestId, signature);
        }
    }

    internal SessionInfo? PriorCreation(string? requestId, string? signature)
    {
        if (requestId == null) return null;
        using var query = Command("""
            SELECT id,signature FROM api_sessions WHERE request_id=$request
            UNION ALL SELECT id,signature FROM named_resolutions WHERE request_id=$request
            """, ("request", requestId));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(1) != signature) throw new RpcFault("request_conflict");
        return Get(row.GetString(0)) ?? throw new RpcFault("not_found");
    }

    internal void RememberResolution(string requestId, string id, string signature)
    {
        using var insert = Command("INSERT INTO named_resolutions(request_id,id,signature) VALUES($request,$id,$signature)",
            ("request", requestId), ("id", id), ("signature", signature));
        insert.ExecuteNonQuery();
    }

    SessionInfo Add(SessionInfo chat, string source, string? requestId = null, string? signature = null)
    {
        using var link = Command("""
            INSERT INTO api_sessions(id,source,request_id,signature,workspace) VALUES($id,$source,$request,$signature,$workspace)
            """, ("id", chat.Id), ("source", source), ("request", requestId), ("signature", signature),
            ("workspace", chat.Workspace));
        link.ExecuteNonQuery();
        return chat;
    }

    public bool Owns(string id) => Get(id) != null;

    public SessionInfo? Get(string id)
    {
        lock (Gate)
        {
            if (_blockedRewinds.Contains(id)) return null;
            using var check = Command("SELECT workspace FROM api_sessions WHERE id=$id", ("id", id));
            var scope = check.ExecuteScalar();
            if (scope == null) return null;
            var chat = _host.Store.Get(id);
            // Moving a conversation in another surface does not grant the API access to
            // the new workspace or expose its old tool output in a chat-only session.
            return chat is { ApiManaged: true } && chat.Workspace == (scope as string) ? chat : null;
        }
    }

    public IReadOnlyList<SessionInfo> List(bool archived = false, int limit = 500, int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (Gate)
        {
            using var query = Command("SELECT id,workspace FROM api_sessions");
            using var rows = query.ExecuteReader();
            var owned = new Dictionary<string, string?>();
            while (rows.Read())
                if (!_blockedRewinds.Contains(rows.GetString(0)))
                    owned.Add(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1));
            var selected = new List<SessionInfo>();
            for (var start = 0; owned.Count != 0 && selected.Count < limit; start += 250)
            {
                var page = _host.Store.List(archived, 250, start);
                foreach (var session in page)
                {
                    if (!owned.Remove(session.Id, out var workspace) || !session.ApiManaged || session.Workspace != workspace) continue;
                    if (offset > 0) offset--;
                    else selected.Add(session);
                    if (selected.Count == limit) break;
                }
                if (page.Count < 250) break;
            }
            return selected;
        }
    }

    public SessionInfo Branch(string id, long? through = null, string? title = null)
    {
        lock (Gate)
        {
            var parent = Get(id) ?? throw new KeyNotFoundException();
            RequireHttpDispatch(id);
            var child = _host.Store.BranchApi(id, parent.Workspace, title, through);
            return Add(child, State(id).Source);
        }
    }

    readonly HashSet<string> _external = [];
    internal event Action<string>? Changed;
    internal bool HttpActive(string id) => _external.Contains(id);

    void CheckIdle(string id, bool deleting = false)
    {
        if (!Owns(id)) throw new KeyNotFoundException();
        using var query = Command("""
            SELECT 1 FROM admissions WHERE session_id=$id AND status IN ('started','queued','unknown')
                AND NOT ($deleting AND status='queued' AND EXISTS(SELECT 1 FROM held_inputs WHERE admission_id=admissions.id))
                LIMIT 1
            """, ("id", id), ("deleting", deleting));
        if (HttpActive(id) || query.ExecuteScalar() != null) throw new InvalidOperationException("The chat is busy.");
    }

    /// <summary>Reserve an HTTP turn before calling the shared AgentHost.</summary>
    public IDisposable BeginTurn(string id)
    {
        lock (Gate)
        {
            CheckIdle(id);
            NextGeneration(id);
            _external.Add(id);
            Changed?.Invoke(id);
            return new TurnLease(this, id);
        }
    }

    /// <summary>Hand the same HTTP reservation to its next run without an intervening idle window.</summary>
    public void AdvanceTurn(string id, IDisposable lease)
    {
        lock (Gate)
        {
            if (lease is not TurnLease active || !active.Owns(this, id) || Get(id) is not { Archived: false, Workspace: null })
                throw new InvalidOperationException("The HTTP session is no longer available.");
            RequireHttpDispatch(id);
            NextGeneration(id);
            Changed?.Invoke(id);
        }
    }

    void NextGeneration(string id)
    {
        using var next = Command("UPDATE api_sessions SET generation=generation+1 WHERE id=$id", ("id", id));
        if (next.ExecuteNonQuery() != 1) throw new KeyNotFoundException();
    }

    sealed class TurnLease(ApiSessionRegistry registry, string id) : IDisposable
    {
        bool _disposed;

        internal bool Owns(ApiSessionRegistry owner, string session) => !_disposed && registry == owner && id == session;

        public void Dispose()
        {
            lock (registry.Gate)
            {
                if (_disposed) return;
                _disposed = true;
                registry._external.Remove(id);
                registry.Changed?.Invoke(id);
            }
        }
    }

    public SessionInfo Update(string id, string? title, bool? pinned, bool? archived, string? model = null)
    {
        lock (Gate)
        {
            if (!Owns(id)) throw new KeyNotFoundException();
            if (archived == true || model != null) CheckIdle(id);
            if (model != null && model != _host.Settings.Model) throw new ArgumentException("Only the configured model is available.");
            if (title != null) _host.Store.Rename(id, title);
            if (pinned != null) _host.Store.Pin(id, pinned.Value);
            if (archived != null) _host.Store.Archive(id, archived.Value);
            if (model != null) _host.Store.SetModel(id, model);
            using var next = Command("UPDATE api_sessions SET revision=revision+1 WHERE id=$id", ("id", id));
            next.ExecuteNonQuery();
            Changed?.Invoke(id);
            return _host.Store.Get(id)!;
        }
    }

    public void Delete(string id)
    {
        lock (Gate)
        {
            CheckIdle(id, deleting: true);
            _host.DeleteChat(id);
            using var remove = Command("DELETE FROM api_sessions WHERE id=$id", ("id", id));
            remove.ExecuteNonQuery();
            Changed?.Invoke(id);
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            _db.Dispose();
            _lease.Dispose();
        }
    }
}
