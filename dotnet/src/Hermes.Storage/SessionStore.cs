using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed record SessionInfo(
    string Id,
    string Title,
    string? Workspace,
    string? Model,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Pinned,
    bool Archived,
    string? ParentId,
    string Draft,
    int MessageCount,
    long InputTokens,
    long OutputTokens)
{
    public bool ApiManaged { get; init; }
}

public sealed record SearchHit(SessionInfo Session, long? Sequence, string Snippet);

/// <summary>
/// A profile-scoped handle to the native database. Writes acquire SQLite's writer
/// lock before reading any state used by the mutation, including branch points.
/// Python state databases are read separately by ImportHermes and never migrated.
/// </summary>
public sealed partial class SessionStore : IDisposable
{
    private const int ApplicationId = 0x484D5331;
    private const int LifetimeVersion = 2;
    private const int SchemaVersion = 3;
    private readonly Lock _gate = new();
    private readonly SqliteConnection _db;
    private readonly string? _databasePath;
    private readonly DatabaseIdentity _identity;
    private bool _replaced;
    private bool _disposed;

    public string Profile { get; }

    public SessionStore(string databasePath, string profile = "default") : this(databasePath, profile, false) { }

    internal static SessionStore CreateBackupTarget(string databasePath, string profile) => new(databasePath, profile, true);

    private SessionStore(string databasePath, string profile, bool backupTarget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        Profile = profile;
        string path = databasePath == ":memory:" ? databasePath : Path.GetFullPath(databasePath);
        if (path != ":memory:")
        {
            PrepareFile(path);
            _databasePath = path;
            _identity = DatabaseIdentity.Read(path)
                ?? throw new IOException("Use a regular conversation database without links.");
        }
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = path == ":memory:" ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWrite,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString());

        try
        {
            _db.Open();
            CheckIdentity();
            Initialize(backupTarget);
        }
        catch
        {
            _retentionLease?.Dispose();
            _db.Dispose();
            throw;
        }
    }

    private static void PrepareFile(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        const UnixFileMode user = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, user | UnixFileMode.UserExecute);
        if (File.Exists(path))
            return;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = user;
            using var file = new FileStream(path, options);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another instance created the database first.
        }
    }

    private void Initialize(bool backupTarget)
    {
        // Check the file identity before changing the journal mode or creating tables.
        using var check = _db.CreateCommand();
        check.CommandText = """
            SELECT application_id, user_version, EXISTS(SELECT 1 FROM sqlite_schema)
            FROM pragma_application_id, pragma_user_version;
            """;
        using (var row = check.ExecuteReader())
        {
            row.Read();
            int id = row.GetInt32(0);
            int version = row.GetInt32(1);
            bool empty = id == 0 && version == 0 && !row.GetBoolean(2);
            if (!empty && (id != ApplicationId || version is < 1 or > SchemaVersion))
                throw new InvalidDataException("This is not a supported native Hermes database. Use import to copy a Python state.db.");
        }

        check.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
        check.ExecuteNonQuery();
        _db.CreateFunction("hermes_lifetime_v2", () => LifetimeVersion, isDeterministic: true);
        _db.CreateCollation("chat_title", (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a?.Normalize(), b?.Normalize()));
        _db.CreateFunction("contains_literal", (string value, string query) =>
            value.Contains(query, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        _db.CreateFunction("within_project", (string? workspace, string folder) =>
            ProjectContains(folder, WorkspacePath(workspace)), isDeterministic: true);
        Write(tx =>
        {
            bool upgrade, fresh, lostProof;
            int version;
            using (var current = Command(tx, """
                SELECT user_version, EXISTS(SELECT 1 FROM sqlite_schema WHERE name IN ('lifetime_markers','legacy_lifetimes')),
                    application_id, EXISTS(SELECT 1 FROM sqlite_schema),
                    EXISTS(SELECT 1 FROM sqlite_schema WHERE type='table' AND name='retention_database')
                FROM pragma_user_version, pragma_application_id
                """))
            using (var row = current.ExecuteReader())
            {
                row.Read();
                fresh = row.GetInt64(0) == 0 && row.GetInt64(2) == 0 && !row.GetBoolean(3);
                if (!fresh && (backupTarget || row.GetInt64(2) != ApplicationId || row.GetInt64(0) is < 1 or > SchemaVersion))
                    throw new InvalidDataException("The conversation database changed during initialization.");
                // Only a genuinely empty database inside the first writer can issue
                // retention ownership. Older open clients do not take that lease.
                version = fresh || row.GetInt64(0) == SchemaVersion ? SchemaVersion : LifetimeVersion;
                lostProof = version != SchemaVersion && row.GetBoolean(4);
                // A v1 initializer can have read the old header before our upgrade and
                // waited for the writer lock. Never reclassify v2 work as legacy.
                upgrade = row.GetInt64(0) == 1 && !row.GetBoolean(1);
            }
            using var schema = Command(tx, $"""
                PRAGMA application_id={ApplicationId};
                PRAGMA user_version={version};
                CREATE TABLE IF NOT EXISTS sessions (
                    id TEXT PRIMARY KEY NOT NULL,
                    profile TEXT NOT NULL,
                    title TEXT NOT NULL,
                    workspace TEXT,
                    model TEXT,
                    created INTEGER NOT NULL,
                    updated INTEGER NOT NULL,
                    pinned INTEGER NOT NULL DEFAULT 0,
                    archived INTEGER NOT NULL DEFAULT 0,
                    parent TEXT REFERENCES sessions(id) ON DELETE SET NULL,
                    draft TEXT NOT NULL DEFAULT '',
                    input_tokens INTEGER NOT NULL DEFAULT 0,
                    output_tokens INTEGER NOT NULL DEFAULT 0
                ) STRICT;
                CREATE INDEX IF NOT EXISTS recents ON sessions(profile, archived, pinned DESC, updated DESC, id);
                CREATE INDEX IF NOT EXISTS branches ON sessions(parent);
                CREATE TABLE IF NOT EXISTS api_managed (
                    session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(id) ON DELETE CASCADE
                ) STRICT;
                CREATE TABLE IF NOT EXISTS queued_inputs (
                    seq INTEGER PRIMARY KEY AUTOINCREMENT,
                    id TEXT NOT NULL UNIQUE,
                    session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                    priority INTEGER NOT NULL DEFAULT 0,
                    content TEXT NOT NULL,
                    names TEXT NOT NULL,
                    attachments TEXT NOT NULL
                ) STRICT;
                CREATE INDEX IF NOT EXISTS pending_order ON queued_inputs(session_id, priority, seq);
                CREATE TABLE IF NOT EXISTS usage_by_day (
                    session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                    day INTEGER NOT NULL,
                    model TEXT NOT NULL,
                    input_tokens INTEGER NOT NULL CHECK(input_tokens>=0),
                    output_tokens INTEGER NOT NULL CHECK(output_tokens>=0),
                    cached_tokens INTEGER NOT NULL CHECK(cached_tokens>=0),
                    requests INTEGER NOT NULL CHECK(requests>0),
                    PRIMARY KEY(session_id, day, model)
                ) STRICT, WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS review_progress (
                    session_id TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE,
                    memory INTEGER NOT NULL,
                    skills INTEGER NOT NULL
                ) STRICT, WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS messages (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    timestamp INTEGER NOT NULL,
                    tool_calls TEXT,
                    tool_call_id TEXT,
                    tool_name TEXT,
                    is_error INTEGER NOT NULL,
                    attachments TEXT,
                    reasoning TEXT,
                    active INTEGER NOT NULL,
                    visible INTEGER NOT NULL,
                    summary_for INTEGER
                ) STRICT;
                CREATE INDEX IF NOT EXISTS transcript ON messages(session_id, visible, id);
                CREATE INDEX IF NOT EXISTS assistant_responses ON messages(session_id, id)
                    WHERE visible=1 AND role='assistant' AND summary_for IS NULL;
                CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
                    content, content='messages', content_rowid='id', tokenize='trigram'
                );
                CREATE TRIGGER IF NOT EXISTS index_message AFTER INSERT ON messages WHEN new.visible BEGIN
                    INSERT INTO messages_fts(rowid, content) VALUES(new.id, new.content);
                END;
                CREATE TRIGGER IF NOT EXISTS unindex_message AFTER DELETE ON messages WHEN old.visible BEGIN
                    INSERT INTO messages_fts(messages_fts, rowid, content) VALUES('delete', old.id, old.content);
                END;
                """);
            schema.ExecuteNonQuery();
            CreateRouteTable(tx);
            ApiRewindSchema(tx);
            ApiDiscardSchema(tx);
            InterruptedSchema(tx);
            PromptRevisionSchema(tx);
            using var projects = Command(tx, ProjectSchema);
            projects.ExecuteNonQuery();
            PromptSchema(tx);
            ReplySchema(tx);
            GoalSchema(tx);
            LoopSchema(tx);
            WorkerSchema(tx);
            SideJobSchema(tx);
            TitleSchema(tx);
            TransferSchema(tx);
            ChatColorSchema(tx);
            LibrarySchema(tx);
            RecoverySchema(tx);
            LifetimeSchema(tx, upgrade);
            if (version == SchemaVersion)
            {
                RetentionSchema(tx);
                if (!backupTarget) OpenRetention(tx, fresh);
            }
            // A v1 initializer that saw an empty file before a concurrent v3
            // creation can still downgrade its header. Retire that proof forever.
            else if (lostProof) DisableRetention(tx);
            MixtureSchema(tx);
            ServiceTierSchema(tx);
            CodexReceiptSchema(tx);
            UnreadSchema(tx);
            ReactionSchema(tx);
        });
        CollectLifetimes(scan: true);
    }

    private static readonly string SessionColumns = SessionColumnsFor("");

    private static string SessionColumnsFor(string roleFilter) => $"""
        s.id, s.title, s.workspace, s.model, s.created, s.updated, s.pinned, s.archived, s.parent, s.draft,
        (SELECT COUNT(*) FROM messages m WHERE m.session_id=s.id AND m.visible=1{roleFilter}), s.input_tokens, s.output_tokens,
        EXISTS(SELECT 1 FROM api_managed WHERE session_id=s.id)
        """;

    public SessionInfo Create(string? title = null, string? workspace = null, string? model = null, bool apiManaged = false) =>
        Write(tx =>
        {
            var row = InsertSession(tx, CleanTitle(title ?? "New chat"), workspace, model, apiManaged: apiManaged);
            if (title != null) MarkTitle(tx, row.Id);
            return row;
        });

    private SessionInfo InsertSession(SqliteTransaction tx, string title, string? workspace, string? model,
        string? parent = null, DateTimeOffset? created = null, bool apiManaged = false, string? reservedId = null)
    {
        string id = reservedId ?? Guid.NewGuid().ToString("N");
        using var insert = Command(tx, """
            INSERT INTO sessions(id, profile, title, workspace, model, parent, created, updated)
            VALUES($id, $profile, $title, $workspace, $model, $parent, $now, $now);
            """, ("id", id), ("profile", Profile), ("title", title), ("workspace", workspace),
            ("model", model), ("parent", parent), ("now", (created ?? DateTimeOffset.UtcNow).UtcTicks));
        insert.ExecuteNonQuery();
        if (apiManaged)
        {
            // Set the local read-only boundary before another client can observe the new chat.
            // This marker never grants access. Network access still requires the separate API registry.
            using var mark = Command(tx, "INSERT INTO api_managed(session_id) VALUES($id)", ("id", id));
            mark.ExecuteNonQuery();
        }
        return Require(tx, id);
    }

    public SessionInfo? Get(string id) => Read(tx => Get(tx, id));

    private SessionInfo? Get(SqliteTransaction tx, string id, bool conversationOnly = false)
    {
        var columns = conversationOnly ? ConversationColumns : SessionColumns;
        using var command = Command(tx, $"SELECT {columns} FROM sessions s WHERE s.id=$id AND s.profile=$profile",
            ("id", id), ("profile", Profile));
        using var row = command.ExecuteReader();
        return row.Read() ? Session(row) : null;
    }

    private SessionInfo Require(SqliteTransaction tx, string id) => Get(tx, id) ?? throw Missing();

    private static KeyNotFoundException Missing() => new("The conversation is not available in this profile.");

    public IReadOnlyList<SessionInfo> List(bool archived = false, int limit = 500, int offset = 0) => Read(tx =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        using var command = Command(tx, $"""
            SELECT {SessionColumns} FROM sessions s
            WHERE s.profile=$profile AND s.archived=$archived
            ORDER BY s.pinned DESC, s.updated DESC, s.id LIMIT $limit OFFSET $offset
            """, ("profile", Profile), ("archived", archived), ("limit", limit), ("offset", offset));
        using var row = command.ExecuteReader();
        var sessions = new List<SessionInfo>();
        while (row.Read())
            sessions.Add(Session(row));
        return sessions;
    });

    private static SessionInfo Session(SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), Text(row, 2), Text(row, 3), Utc(row.GetInt64(4)), Utc(row.GetInt64(5)),
        row.GetBoolean(6), row.GetBoolean(7), Text(row, 8), row.GetString(9), row.GetInt32(10),
        row.GetInt64(11), row.GetInt64(12)) { ApiManaged = row.GetBoolean(13) };

    private static string? Text(SqliteDataReader row, int field) => row.IsDBNull(field) ? null : row.GetString(field);

    private static DateTimeOffset Utc(long ticks) => new(ticks, TimeSpan.Zero);

    public void Rename(string id, string title) => Write(tx => Rename(tx, id, CleanTitle(title)));
    public void Pin(string id, bool pinned) => Set(id, "pinned", pinned);
    public void Archive(string id, bool archived) => Set(id, "archived", archived);
    public void SetWorkspace(string id, string? workspace) => Set(id, "workspace", workspace);
    public void SetModel(string id, string? model) => Set(id, "model", model);
    internal Func<string, IDisposable>? BeforeDraftWrite { get; set; }

    public void SaveDraft(string id, string draft)
    {
        using var guard = BeforeDraftWrite?.Invoke(id);
        Set(id, "draft", draft ?? "");
    }

    /// <summary>Save only a draft the editor actually observed. An identical value is an idempotent save.</summary>
    public bool TrySaveDraft(string id, string expected, string draft)
    {
        using var guard = BeforeDraftWrite?.Invoke(id);
        return SaveObservedDraft(id, expected, draft);
    }

    private bool SaveObservedDraft(string id, string expected, string draft) => Write(tx =>
    {
        var current = Require(tx, id);
        if (current.ApiManaged)
            throw new InvalidOperationException("Branch this shared API chat before saving a private draft.");
        if (current.Draft == draft) return true;
        if (current.Draft != expected) return false;
        using var update = Command(tx, "UPDATE sessions SET draft=$draft WHERE id=$id AND profile=$profile AND draft=$expected",
            ("draft", draft), ("id", id), ("profile", Profile), ("expected", expected));
        return update.ExecuteNonQuery() == 1;
    });

    private void Set(string id, string column, object? value) => Write(tx =>
    {
        if (column == "draft" && Require(tx, id).ApiManaged)
            throw new InvalidOperationException("Branch this shared API chat before saving a private draft.");
        using var update = Command(tx, $"UPDATE sessions SET {column}=$value WHERE id=$id AND profile=$profile",
            ("value", value), ("id", id), ("profile", Profile));
        if (update.ExecuteNonQuery() != 1)
            throw Missing();
    });

    public void AddUsage(string id, long inputTokens, long outputTokens, string? model = null,
        long cachedTokens = 0, DateTimeOffset? timestamp = null) =>
        Write(tx => RecordSessionUsage(tx, id, inputTokens, outputTokens, model, cachedTokens,
            DateOnly.FromDateTime((timestamp ?? DateTimeOffset.UtcNow).UtcDateTime)));

    private void RecordSessionUsage(SqliteTransaction tx, string id, long inputTokens, long outputTokens,
        string? model, long cachedTokens, DateOnly day)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(cachedTokens);
        using var update = Command(tx, """
            UPDATE sessions SET input_tokens=input_tokens+$input, output_tokens=output_tokens+$output
            WHERE id=$id AND profile=$profile RETURNING model
            """, ("input", inputTokens), ("output", outputTokens), ("id", id), ("profile", Profile));
        using (var row = update.ExecuteReader())
        {
            if (!row.Read())
                throw Missing();
            model ??= Text(row, 0);
        }
        RecordUsage(tx, id, day, model, inputTokens, outputTokens, cachedTokens, 1);
    }

    public void Delete(string id) => Write(tx =>
    {
        RequireNoRecovery(tx, id, Profile);
        using var delete = Command(tx, "DELETE FROM sessions WHERE id=$id AND profile=$profile",
            ("id", id), ("profile", Profile));
        if (delete.ExecuteNonQuery() != 1)
            throw Missing();
    });

    private static string CleanTitle(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        string title = Whitespace().Replace(Invisible().Replace(value, ""), " ").Trim();
        if (title.Length == 0)
            return "New chat";
        if (title.EnumerateRunes().Count() > 100)
            throw new ArgumentException("Conversation titles are limited to 100 characters.", nameof(value));
        return title;
    }

    [GeneratedRegex(@"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f\u200b-\u200f\u2028-\u202e\u2060-\u2069\ufeff\ufffc\ufff9-\ufffb]")]
    private static partial Regex Invisible();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue("$" + name, value ?? DBNull.Value);
        return command;
    }

    private T Read<T>(Func<SqliteTransaction, T> operation) => Transact(operation, deferred: true);
    private T Write<T>(Func<SqliteTransaction, T> operation) => Transact(operation, deferred: false);

    private void Write(Action<SqliteTransaction> operation) => Write(tx =>
    {
        operation(tx);
        return true;
    });

    private T Transact<T>(Func<SqliteTransaction, T> operation, bool deferred)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CheckIdentity();
            bool committed = false;
            try
            {
                using var tx = _db.BeginTransaction(deferred);
                T value = operation(tx);
                CheckIdentity();
                _markers?.Recheck();
                tx.Commit();
                committed = true;
                return value;
            }
            finally
            {
                if (_markers != null) CloseMarkers(committed, deferred);
            }
        }
    }

    private void CheckIdentity()
    {
        if (Replaced())
            throw new IOException("The conversation database was moved or replaced. Reopen this profile and check the last turn before retrying.");
    }

    private bool Replaced()
    {
        if (_replaced) return true;
        if (_databasePath == null || DatabaseIdentity.Read(_databasePath) == _identity) return false;
        _replaced = true;
        // A stale connection must not checkpoint its old log onto a replacement
        // or unlink the replacement's WAL and shared index when it closes.
        SQLitePCL.raw.sqlite3_db_config(_db.Handle!, SQLitePCL.raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE, 1, out _);
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _workerLifetime?.Dispose();
            _disposed = true;
            try
            {
                Replaced();
                _db.Dispose();
            }
            finally { _retentionLease?.Dispose(); }
        }
    }
}
