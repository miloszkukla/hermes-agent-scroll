using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Routines;

/// <summary>One dedicated database per profile, shared by the CLI and desktop.</summary>
internal sealed partial class RoutineStore
{
    private const int ApplicationId = 0x48525431;
    private const int SchemaVersion = 2;
    private readonly string _connectionString;
    private readonly string _path;

    internal bool UsesDatabase(string path) => string.Equals(_path, Path.GetFullPath(path),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public RoutineStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _path = Path.GetFullPath(databasePath);
        using var admission = Hermes.Core.ProfileLedgerGuard.Enter(_path);
        CheckLinks();
        var directory = Path.GetDirectoryName(_path)!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (!File.Exists(_path))
            {
                using var file = new FileStream(_path, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.ReadWrite,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            SELECT application_id, user_version, EXISTS(SELECT 1 FROM sqlite_schema),
              (SELECT group_concat(name) FROM pragma_table_info('routines')),
              (SELECT group_concat(name) FROM pragma_table_info('routine_runs'))
            FROM pragma_application_id, pragma_user_version;
            """;
        int version;
        using (var row = setup.ExecuteReader())
        {
            row.Read();
            int id = row.GetInt32(0);
            version = row.GetInt32(1);
            // Recognize earlier native files by their two exact column lists. A
            // Python state.db or a database belonging to another app stays untouched.
            bool legacy = row[3] as string == "id,draft,created_at,next_at,run_count" &&
                row[4] as string == "ordinal,id,routine_id,scheduled_at,started_at,finished_at,status,manual,output,error,missed_count,cancel_requested";
            bool unstamped = id == 0 && version == 0 && (!row.GetBoolean(2) || legacy);
            if (!unstamped && (id != ApplicationId || version is < 1 or > SchemaVersion))
                throw new InvalidDataException("This file is not a supported native Hermes routine database.");
        }
        setup.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
        setup.ExecuteNonQuery();
        using var transaction = db.BeginTransaction(deferred: false);
        setup.Transaction = transaction;
        setup.CommandText = $"""
            PRAGMA application_id={ApplicationId};
            PRAGMA user_version={SchemaVersion};
            CREATE TABLE IF NOT EXISTS routines (
                id TEXT PRIMARY KEY,
                draft TEXT NOT NULL,
                created_at INTEGER NOT NULL,
                next_at INTEGER,
                run_count INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS due_routines ON routines(next_at);
            CREATE TABLE IF NOT EXISTS routine_suggestions (
                ordinal INTEGER PRIMARY KEY,
                id TEXT NOT NULL UNIQUE,
                key_hash TEXT NOT NULL UNIQUE,
                stamp TEXT NOT NULL,
                body TEXT,
                resolved INTEGER UNIQUE,
                routine_id TEXT,
                CHECK ((body IS NOT NULL AND resolved IS NULL AND routine_id IS NULL)
                    OR (body IS NULL AND resolved IS NOT NULL))
            );
            CREATE TABLE IF NOT EXISTS routine_runs (
                ordinal INTEGER PRIMARY KEY,
                id TEXT NOT NULL UNIQUE,
                routine_id TEXT NOT NULL REFERENCES routines(id) ON DELETE CASCADE,
                scheduled_at INTEGER,
                started_at INTEGER NOT NULL,
                finished_at INTEGER,
                status TEXT NOT NULL,
                manual INTEGER NOT NULL,
                output TEXT,
                error TEXT,
                missed_count INTEGER NOT NULL,
                cancel_requested INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS routine_history ON routine_runs(routine_id, ordinal);
            CREATE UNIQUE INDEX IF NOT EXISTS active_run ON routine_runs(routine_id) WHERE status = 'Running';
            CREATE TABLE IF NOT EXISTS routine_inbox (
                ordinal INTEGER PRIMARY KEY,
                run_id TEXT NOT NULL UNIQUE REFERENCES routine_runs(id) ON DELETE CASCADE,
                routine_name TEXT NOT NULL,
                session_id TEXT UNIQUE,
                delivered_at INTEGER,
                unread INTEGER NOT NULL DEFAULT 0 CHECK (unread IN (0, 1) AND (unread = 0 OR delivered_at IS NOT NULL))
            );
            CREATE INDEX IF NOT EXISTS inbox_delivery ON routine_inbox(delivered_at DESC, ordinal DESC)
                WHERE delivered_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS inbox_unread ON routine_inbox(delivered_at DESC, ordinal DESC)
                WHERE delivered_at IS NOT NULL AND unread = 1;
            """;
        setup.ExecuteNonQuery();
        if (version < SchemaVersion)
        {
            // Existing results are history. Never guess a chat from a title, prompt,
            // or text response, and never badge old results as newly delivered.
            db.CreateFunction("inbox_label", (string? name) => RoutineInbox.Label(name));
            db.CreateFunction("inbox_visible", (string status, string? output) =>
                RoutineInbox.Visible(Enum.Parse<RoutineRunStatus>(status), output));
            setup.CommandText = """
                INSERT OR IGNORE INTO routine_inbox (run_id, routine_name, delivered_at)
                SELECT r.id, inbox_label(json_extract(j.draft, '$.Name')),
                    CASE WHEN r.finished_at IS NOT NULL AND inbox_visible(r.status, r.output) THEN r.finished_at END
                FROM routine_runs r JOIN routines j ON j.id = r.routine_id
                ORDER BY r.ordinal;
                """;
            setup.ExecuteNonQuery();
        }
        transaction.Commit();
        // A missing file after startup may be a disconnected volume. Wait for
        // the existing store instead of creating an empty replacement.
        _connectionString = new SqliteConnectionStringBuilder(_connectionString) { Mode = SqliteOpenMode.ReadWrite }.ToString();
    }

    private void CheckLinks()
    {
        if (new FileInfo(_path).LinkTarget != null || new FileInfo(_path + "-wal").LinkTarget != null ||
            new FileInfo(_path + "-shm").LinkTarget != null || new FileInfo(_path + "-journal").LinkTarget != null)
            throw new IOException("The routine database and its journal files cannot be symbolic links.");
    }

    // The operating system releases this lock if the owner dies. A long-running
    // but healthy callback never loses its claim merely because a timeout passed.
    public FileStream Lease(string runId)
    {
        var id = Guid.ParseExact(runId, "N");
        return new FileStream($"{_path}.{id:N}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    public T Read<T>(Func<Session, T> action)
    {
        CheckLinks();
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        return action(new Session(db, null));
    }

    public T Write<T>(Func<Session, T> action)
    {
        CheckLinks();
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var result = action(new Session(db, transaction));
        transaction.Commit();
        return result;
    }

    internal sealed partial class Session(SqliteConnection db, SqliteTransaction? transaction)
    {
        private SqliteCommand Command(string sql, params (string Name, object? Value)[] values)
        {
            var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in values)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return command;
        }

        private const string Summary = """
            SELECT j.id, j.draft, j.created_at, j.next_at, j.run_count, r.started_at, r.status, r.error
            FROM routines j LEFT JOIN routine_runs r ON r.ordinal = COALESCE(
                (SELECT ordinal FROM routine_runs WHERE routine_id = j.id AND status = 'Running'),
                (SELECT max(ordinal) FROM routine_runs WHERE routine_id = j.id)
            )
            """;

        private static DateTimeOffset? Time(SqliteDataReader row, int field) =>
            row.IsDBNull(field) ? null : new DateTimeOffset(row.GetInt64(field), TimeSpan.Zero);

        private static string? Text(SqliteDataReader row, int field) =>
            row.IsDBNull(field) ? null : row.GetString(field);

        private static Routine ReadRoutine(SqliteDataReader row) => new(
            row.GetString(0),
            JsonSerializer.Deserialize<RoutineDraft>(row.GetString(1)) ?? throw new InvalidDataException("Missing routine definition."),
            Time(row, 2)!.Value,
            Time(row, 3),
            row.GetInt32(4),
            Time(row, 5),
            row.IsDBNull(6) ? null : Enum.Parse<RoutineRunStatus>(row.GetString(6)),
            Text(row, 7));

        public Routine? Find(string id)
        {
            using var command = Command(Summary + " WHERE j.id = $id", ("$id", id));
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadRoutine(reader) : null;
        }

        public Routine Get(string id) => Find(id) ?? throw new KeyNotFoundException("Routine not found.");

        public List<Routine> List()
        {
            using var command = Command(Summary + " ORDER BY j.created_at DESC, j.rowid DESC");
            using var reader = command.ExecuteReader();
            List<Routine> result = [];
            while (reader.Read())
                result.Add(ReadRoutine(reader));
            return result;
        }

        public (List<Routine> Jobs, int Unreadable) Due(DateTimeOffset now)
        {
            using var command = Command(Summary + """
                 WHERE j.next_at <= $now AND CASE WHEN json_valid(j.draft)
                    THEN json_type(j.draft, '$.Paused') = 'false' ELSE 1 END
                    AND (r.status IS NULL OR r.status <> 'Running')
                ORDER BY j.next_at, j.rowid
                """, ("$now", now.UtcTicks));
            using var reader = command.ExecuteReader();
            List<Routine> jobs = [];
            int unreadable = 0;
            while (reader.Read())
            {
                try
                {
                    var job = ReadRoutine(reader);
                    if (string.IsNullOrWhiteSpace(job.Prompt) || string.IsNullOrWhiteSpace(job.Name))
                        unreadable++;
                    else if (!job.Paused)
                        jobs.Add(job);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentOutOfRangeException or OverflowException)
                {
                    // A corrupted definition must never run or block unrelated reminders.
                    unreadable++;
                }
            }
            return (jobs, unreadable);
        }

        public Routine Save(Routine routine)
        {
            using var command = Command("""
                INSERT INTO routines (id, draft, created_at, next_at, run_count)
                VALUES ($id, $draft, $created, $next, $count)
                ON CONFLICT(id) DO UPDATE SET
                    draft = excluded.draft, next_at = excluded.next_at, run_count = excluded.run_count
                """,
                ("$id", routine.Id), ("$draft", JsonSerializer.Serialize(routine.Draft)),
                ("$created", routine.CreatedAt.UtcTicks), ("$next", routine.NextRunAt?.UtcTicks), ("$count", routine.RunCount));
            command.ExecuteNonQuery();
            return routine;
        }

        public bool Delete(string id)
        {
            using var command = Command("DELETE FROM routines WHERE id = $id", ("$id", id));
            return command.ExecuteNonQuery() != 0;
        }

        public List<RoutineRun> Runs(string? id = null, int limit = -1)
        {
            // Omit the routine id only when scanning for orphaned executions.
            using var command = Command(FullRun +
                " FROM routine_runs r LEFT JOIN routine_inbox i ON i.run_id = r.id" +
                (id is null ? " WHERE r.status = 'Running'" : " WHERE r.routine_id = $id") +
                " ORDER BY r.ordinal DESC LIMIT $limit", ("$limit", limit));
            if (id is not null)
                command.Parameters.AddWithValue("$id", id);
            return ReadRuns(command);
        }

        public void Add(RoutineRun run)
        {
            using var command = Command("""
                INSERT INTO routine_runs (id, routine_id, scheduled_at, started_at, finished_at, status, manual, error, missed_count)
                VALUES ($id, $routine, $due, $start, $end, $status, $manual, $error, $misses)
                """,
                ("$id", run.Id), ("$routine", run.RoutineId), ("$due", run.ScheduledAt?.UtcTicks),
                ("$start", run.StartedAt.UtcTicks), ("$end", run.FinishedAt?.UtcTicks), ("$status", run.Status.ToString()),
                ("$manual", run.Manual), ("$error", run.Error), ("$misses", run.MissedCount));
            command.ExecuteNonQuery();
            using var metadata = Command("INSERT INTO routine_inbox (run_id, routine_name) VALUES ($id, $name)",
                ("$id", run.Id), ("$name", run.RoutineName));
            metadata.ExecuteNonQuery();
        }

        public RoutineRun? Finish(RoutineRun run)
        {
            using var command = Command("""
                UPDATE routine_runs SET finished_at = $end, status = $status, output = $output, error = $error
                WHERE id = $id AND status = 'Running'
                """,
                ("$id", run.Id), ("$end", run.FinishedAt?.UtcTicks), ("$status", run.Status.ToString()),
                ("$output", run.Output), ("$error", run.Error));
            return command.ExecuteNonQuery() == 1 ? FileResult(run) : null;
        }

        public bool RequestCancel(string routineId)
        {
            using var command = Command("""
                UPDATE routine_runs SET cancel_requested = 1 WHERE routine_id = $id AND status = 'Running'
                """, ("$id", routineId));
            return command.ExecuteNonQuery() == 1;
        }

        public bool CancellationRequested(string runId)
        {
            using var command = Command("SELECT cancel_requested FROM routine_runs WHERE id = $id", ("$id", runId));
            return command.ExecuteScalar() is not 0L;
        }
    }
}
