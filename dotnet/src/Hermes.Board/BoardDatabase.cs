using Microsoft.Data.Sqlite;

namespace Hermes.Board;

/// <summary>One SQLite transaction per operation, with writer locks acquired before any dependency checks.</summary>
internal sealed class BoardDatabase
{
    private const int ApplicationId = 0x48424E31;
    private const int Version = 1;
    private readonly string _connectionString;
    private readonly string _directory;
    internal string Path { get; }

    internal BoardDatabase(string profileHome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileHome);
        _directory = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(profileHome));
        Path = System.IO.Path.Combine(_directory, "kanban.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path, Pooling = false, ForeignKeys = true, DefaultTimeout = 5
        }.ToString();
    }

    private void Prepare()
    {
        if (new DirectoryInfo(_directory).LinkTarget != null)
            throw new UnauthorizedAccessException("The board profile cannot be a symbolic link.");
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (new FileInfo(Path + suffix).LinkTarget != null)
                throw new UnauthorizedAccessException("Board databases cannot use symbolic links.");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_directory);
            return;
        }
        const UnixFileMode access = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Directory.CreateDirectory(_directory, access | UnixFileMode.UserExecute);
        if (File.Exists(Path))
            return;
        try
        {
            using var stream = new FileStream(Path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = access
            });
        }
        catch (IOException) when (File.Exists(Path))
        {
            // The profile can be open in a second application.
        }
    }

    internal T Run<T>(bool write, Func<BoardTransaction, T> operation, long? expectedVersion = null)
    {
        using var admission = Hermes.Core.ProfileLedgerGuard.Enter(Path);
        Prepare();
        using var database = new SqliteConnection(_connectionString);
        database.Open();
        using (var setup = database.CreateCommand())
        {
            setup.CommandText = "PRAGMA trusted_schema = OFF;";
            setup.ExecuteNonQuery();
        }
        // Initialize under an immediate transaction even when the first caller is a reader.
        var empty = new FileInfo(Path).Length == 0;
        using var transaction = database.BeginTransaction(deferred: !write && !empty);
        var db = new BoardTransaction(database, transaction);
        var identity = db.Query("""
            SELECT application_id, user_version, EXISTS(SELECT 1 FROM sqlite_schema)
            FROM pragma_application_id, pragma_user_version;
            """, r => (Id: r.GetInt32(0), Version: r.GetInt32(1), Used: r.GetBoolean(2))).Single();
        if (identity is (0, 0, false))
            db.Execute(Schema);
        else if (identity.Id != ApplicationId || identity.Version != Version)
            throw new InvalidDataException("This file is not a native Hermes board. Existing databases cannot be adopted.");
        if (write && expectedVersion.HasValue && db.Version != expectedVersion.Value)
            throw new InvalidOperationException("The board changed during approval. Review the current task before retrying.");
        var result = operation(db);
        transaction.Commit();
        return result;
    }

    private static readonly string Schema = $"""
        PRAGMA application_id = {ApplicationId};
        PRAGMA user_version = {Version};
        CREATE TABLE tasks (
            id TEXT PRIMARY KEY NOT NULL,
            title TEXT NOT NULL, body TEXT, assignee TEXT, tenant TEXT,
            status TEXT NOT NULL CHECK(status IN ('triage','todo','ready','running','blocked','review','done','archived')),
            priority INTEGER NOT NULL, result TEXT, idempotency_key TEXT,
            created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL,
            started_at INTEGER, completed_at INTEGER,
            block_kind TEXT, block_recurrences INTEGER NOT NULL DEFAULT 0,
            resume_status TEXT, implementer TEXT
        );
        CREATE UNIQUE INDEX active_dedup ON tasks(idempotency_key)
            WHERE idempotency_key IS NOT NULL AND status <> 'archived';
        CREATE INDEX queue ON tasks(status, priority DESC, created_at);
        CREATE TABLE task_links (
            parent_id TEXT NOT NULL REFERENCES tasks(id),
            child_id TEXT NOT NULL REFERENCES tasks(id),
            PRIMARY KEY(parent_id, child_id), CHECK(parent_id <> child_id)
        );
        CREATE INDEX parents ON task_links(child_id);
        CREATE TABLE task_comments (
            id INTEGER PRIMARY KEY,
            task_id TEXT NOT NULL REFERENCES tasks(id),
            author TEXT NOT NULL, body TEXT NOT NULL, created_at INTEGER NOT NULL
        );
        CREATE INDEX comments ON task_comments(task_id, id);
        CREATE TABLE task_events (
            id INTEGER PRIMARY KEY,
            task_id TEXT NOT NULL REFERENCES tasks(id),
            kind TEXT NOT NULL, from_status TEXT, to_status TEXT,
            detail TEXT, created_at INTEGER NOT NULL
        );
        CREATE INDEX events ON task_events(task_id, id);
        """;
}

internal sealed class BoardTransaction(SqliteConnection database, SqliteTransaction transaction)
{
    internal long Now { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal long Version => Scalar("SELECT COALESCE(MAX(id), 0) FROM task_events;");

    private SqliteCommand Command(string sql, object?[] parameters)
    {
        var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < parameters.Length; i++)
            command.Parameters.AddWithValue($"$p{i}", parameters[i] ?? DBNull.Value);
        return command;
    }

    internal int Execute(string sql, params object?[] parameters)
    {
        using var command = Command(sql, parameters);
        return command.ExecuteNonQuery();
    }

    internal long Scalar(string sql, params object?[] parameters)
    {
        using var command = Command(sql, parameters);
        return (long)command.ExecuteScalar()!;
    }

    internal List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] parameters)
    {
        using var command = Command(sql, parameters);
        using var rows = command.ExecuteReader();
        var result = new List<T>();
        while (rows.Read())
            result.Add(map(rows));
        return result;
    }

    internal void Event(string taskId, string kind, string? from, string? to, string? detail = null)
    {
        Execute("""
            INSERT INTO task_events(task_id, kind, from_status, to_status, detail, created_at)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5);
            UPDATE tasks SET updated_at=$p5 WHERE id=$p0;
            """, taskId, kind, from, to, detail, Now);
    }
}
