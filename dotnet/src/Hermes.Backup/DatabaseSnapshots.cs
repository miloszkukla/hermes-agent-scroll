using System.Text.Json;
using Hermes.Board;
using Hermes.Routines;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.Backup;

public static partial class ProfileBackup
{
    private static readonly string[] RetentionTables = ["retention_database", "retention_policies", "retention_origins"];

    private static readonly string[] TransferTables =
        ["transfer_profiles", "transfer_candidates", "transfer_offers", "transfer_acceptances"];

    // One SQLite read transaction per database pins a consistent view including
    // committed WAL pages. Rebuild into trusted empty native schemas. Never copy
    // free pages, sidecars, arbitrary schema code, FTS internals or another profile.
    private static void Snapshot(string name, string sourcePath, string sourceProfile, string stagedHome,
        string stagedProfile, BackupContents data, CancellationToken token, bool restoring)
    {
        if (new FileInfo(sourcePath).Length > LimitFor(name))
            throw new InvalidDataException("A profile database exceeds 512 MiB.");
        string destination = Path.Combine(stagedHome, name);
        string[] tables;
        switch (name)
        {
            case "conversations.db":
                // A normal new database can acquire a retention owner. A portable
                // copy must never mint one, even temporarily in a free SQLite page.
                using (SessionStore.CreateBackupTarget(destination, stagedProfile)) { }
                tables = ["sessions", "explicit_titles", "messages", "interrupted_messages", "queued_inputs", "usage_by_day", "usage_service_tiers", "usage_codex_unknown", "review_progress", "named_projects", "project_folders"];
                break;
            case "kanban.db":
                new BoardStore(stagedHome).List(limit: 1);
                tables = ["tasks", "task_links", "task_comments", "task_events"];
                break;
            case "routines.db":
                _ = new RoutineScheduler(destination, (_, _) => throw new InvalidOperationException());
                tables = ["routines", "routine_runs", "routine_inbox"];
                break;
            default:
                throw new InvalidDataException("Unknown profile database.");
        }

        try
        {
            using var source = Open(sourcePath, true);
            using var target = Open(destination, false);
            using var read = source.BeginTransaction(deferred: true);
            using var write = target.BeginTransaction(deferred: false);
            CheckSource(name, read, write, restoring);
            bool legacyInbox = name == "routines.db" && Number(read, "PRAGMA user_version") == 1;
            using (var defer = Query(write, "PRAGMA defer_foreign_keys=ON")) defer.ExecuteNonQuery();
            foreach (string table in tables)
            {
                token.ThrowIfCancellationRequested();
                using var exists = Query(read, $"SELECT 1 FROM sqlite_schema WHERE type='table' AND name='{table}'");
                if (exists.ExecuteScalar() == null)
                {
                    if (table is "interrupted_messages" or "explicit_titles" or "queued_inputs" or "usage_by_day" or "usage_service_tiers" or "usage_codex_unknown" or "review_progress" or "named_projects" or "project_folders" ||
                        table == "routine_inbox" && legacyInbox) continue;
                    throw new InvalidDataException("A required database table is missing.");
                }
                int count = CopyRows(read, write, table, sourceProfile, stagedProfile, token);
                switch (table)
                {
                    case "sessions": data.Sessions = count; break;
                    case "queued_inputs": data.QueuedInputs = count; break;
                    case "named_projects": data.Projects = count; break;
                    case "tasks": data.Tasks = count; break;
                    case "routines": data.Routines = count; break;
                }
            }

            if (name == "conversations.db")
            {
                CopyMixtureReceipts(read, write, sourceProfile, token);
                SessionStore.ValidateServiceTiers(write);
                SessionStore.ValidateCodexUsage(write);
            }
            if (name == "routines.db")
                QuiesceRoutines(write, stagedHome);
            if (legacyInbox)
            {
                using var version = Query(write, "PRAGMA user_version=1");
                version.ExecuteNonQuery();
            }
            if (name == "conversations.db")
            {
                foreach (string table in RetentionTables) RequireEmpty(write, table);
                foreach (string table in TransferTables) RequireEmpty(write, table);
                RequireEmpty(write, "file_recovery");
                if (File.Exists(destination + ".hermes-retention"))
                    throw new InvalidDataException("A portable conversation database cannot have a retention owner.");
            }
            CheckIntegrity(write);
            token.ThrowIfCancellationRequested();
            write.Commit();
            read.Commit();
            if (legacyInbox)
            {
                // Let the native migration decide which historical results
                // belong in the inbox. Only touch the staged copy.
                target.Close();
                _ = new RoutineScheduler(destination, (_, _) => throw new InvalidOperationException());
                using var migrated = Open(destination, false);
                using var view = migrated.BeginTransaction(deferred: true);
                CheckIntegrity(view);
                view.Commit();
            }
        }
        catch (SqliteException)
        {
            throw new InvalidDataException($"Unable to snapshot {name}. Check its format and integrity.");
        }
    }

    private static SqliteConnection Open(string path, bool readOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            ForeignKeys = true, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            using var setup = connection.CreateCommand();
            setup.CommandText = readOnly
                ? "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON; PRAGMA cell_size_check=ON;"
                : "PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL;";
            setup.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Query(SqliteTransaction tx, string text)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = text;
        return command;
    }

    private static long Number(SqliteTransaction tx, string sql)
    {
        using var command = Query(tx, sql);
        return (long)command.ExecuteScalar()!;
    }

    private static void RequireEmpty(SqliteTransaction tx, string table)
    {
        if (Number(tx, $"SELECT EXISTS(SELECT 1 FROM {table})") != 0)
            throw new InvalidDataException("A portable conversation database cannot contain session retention records.");
    }

    private static void CheckSource(string name, SqliteTransaction source, SqliteTransaction target, bool restoring)
    {
        long version = Number(source, "PRAGMA user_version");
        if (Number(source, "PRAGMA application_id") != Number(target, "PRAGMA application_id") ||
            version < 1 || version > Number(target, "PRAGMA user_version") ||
            Number(source, "PRAGMA page_size") * Number(source, "PRAGMA page_count") > LimitFor(name))
            throw new InvalidDataException($"The format or size of {name} is unsupported.");

        // Validate all objects before querying a table. Only native DDL is
        // recognized, including the FTS triggers that the target recreates.
        static Dictionary<string, string> Schema(SqliteTransaction tx)
        {
            using var command = Query(tx, """
                SELECT name, sql FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT GLOB 'sqlite_*' LIMIT 193
                """);
            using var rows = command.ExecuteReader();
            var objects = new Dictionary<string, string>(StringComparer.Ordinal);
            while (rows.Read())
                if (objects.Count >= 192 || !objects.TryAdd(rows.GetString(0), rows.GetString(1)))
                    throw new InvalidDataException("Unexpected database schema.");
            return objects;
        }

        var expected = Schema(target);
        var actual = Schema(source);
        if (actual.Any(item => expected.GetValueOrDefault(item.Key) != item.Value))
            throw new InvalidDataException($"Unexpected database structure in {name}.");
        if (name == "conversations.db")
        {
            if (version >= 3 && expected.Keys.Any(key => key.StartsWith("retention_", StringComparison.Ordinal) && !actual.ContainsKey(key)))
                throw new InvalidDataException("The selected conversation database has an incomplete retention schema.");
            if (actual.ContainsKey("api_discard_proofs") != actual.ContainsKey("interrupted_messages"))
                throw new InvalidDataException("The selected conversation database has an incomplete interruption schema.");
            if (actual.ContainsKey("codex_dispatches") != actual.ContainsKey("usage_codex_unknown"))
                throw new InvalidDataException("The selected conversation database has an incomplete Codex usage schema.");
            if (restoring && actual.ContainsKey("codex_dispatches") &&
                Number(source, "SELECT EXISTS(SELECT 1 FROM codex_dispatches)") != 0)
                throw new InvalidDataException("A portable database cannot contain local Codex dispatch records.");
            if (restoring && actual.ContainsKey("api_discard_proofs") &&
                Number(source, "SELECT EXISTS(SELECT 1 FROM api_discard_proofs)") != 0)
                throw new InvalidDataException("A portable database cannot contain gateway execution proofs.");
            if (restoring && actual.ContainsKey("file_recovery") &&
                Number(source, "SELECT EXISTS(SELECT 1 FROM file_recovery)") != 0)
                throw new InvalidDataException("A portable database cannot contain retained file versions.");
            if (restoring && actual.ContainsKey("reply_quotes") &&
                Number(source, "SELECT EXISTS(SELECT 1 FROM reply_quotes)") != 0)
                throw new InvalidDataException("A portable database cannot contain private reply excerpts.");
            if (TransferTables.Any(actual.ContainsKey) && !TransferTables.All(actual.ContainsKey))
                throw new InvalidDataException("The selected conversation database has an incomplete messaging transfer schema.");
            if (restoring)
                foreach (string table in TransferTables)
                    if (actual.ContainsKey(table) && Number(source, $"SELECT EXISTS(SELECT 1 FROM {table})") != 0)
                        throw new InvalidDataException("A portable database cannot contain messaging transfer records.");
            // Only a live source may have retention records. A portable archive
            // may lack these tables entirely (v1/v2) but cannot confer authority.
            if (restoring)
                foreach (string table in RetentionTables)
                    if (actual.ContainsKey(table)) RequireEmpty(source, table);
        }
        CheckIntegrity(source);
    }

    private static void CheckIntegrity(SqliteTransaction tx)
    {
        using var quick = Query(tx, "PRAGMA quick_check(1)");
        using var references = Query(tx, "PRAGMA foreign_key_check");
        if (quick.ExecuteScalar() as string != "ok" || references.ExecuteScalar() != null)
            throw new InvalidDataException("The selected database failed its integrity check.");
    }

    private static int CopyRows(SqliteTransaction source, SqliteTransaction destination, string table,
        string sourceProfile, string destinationProfile, CancellationToken token)
    {
        // Names come only from the fixed lists above. Preserve row identifiers
        // for transcript boundaries, review marks, queued inputs and task links.
        string condition = table switch
        {
            "sessions" or "named_projects" => " WHERE profile=$profile",
            "explicit_titles" or "messages" or "queued_inputs" or "usage_by_day" or "usage_service_tiers" or "usage_codex_unknown" or "review_progress" =>
                " WHERE session_id IN (SELECT id FROM sessions WHERE profile=$profile)",
            "project_folders" => " WHERE project_id IN (SELECT id FROM named_projects WHERE profile=$profile)",
            "interrupted_messages" => " WHERE message_id IN (SELECT m.id FROM messages m JOIN sessions s ON s.id=m.session_id WHERE s.profile=$profile)",
            _ => ""
        };
        string order = table switch
        {
            "usage_by_day" or "usage_codex_unknown" => "session_id, day, model",
            "usage_service_tiers" => "session_id, day, model, requested, reported, incomplete",
            "explicit_titles" or "review_progress" => "session_id",
            _ => "rowid"
        };
        using var select = Query(source, $"SELECT * FROM {table}{condition} ORDER BY {order}");
        if (condition.Length > 0) select.Parameters.AddWithValue("$profile", sourceProfile);
        using var rows = select.ExecuteReader();
        var values = Enumerable.Range(0, rows.FieldCount).Select(i => "$v" + i).ToArray();
        using var insert = Query(destination, $"INSERT INTO {table} VALUES({string.Join(',', values)})");
        foreach (var parameter in values) insert.Parameters.AddWithValue(parameter, DBNull.Value);
        int profile = table is "sessions" or "named_projects" ? rows.GetOrdinal("profile") : -1;
        int draft = table == "routines" ? rows.GetOrdinal("draft") : -1;
        int count = 0;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < values.Length; i++)
            {
                var value = i == profile ? destinationProfile :
                    i == draft ? PausedDraft(rows.GetString(i)) : rows.GetValue(i);
                insert.Parameters[i].Value = value;
            }
            insert.ExecuteNonQuery();
            count++;
        }
        return count;
    }

    private static string PausedDraft(string json)
    {
        try
        {
            var draft = JsonSerializer.Deserialize<RoutineDraft>(json, new JsonSerializerOptions
            {
                AllowDuplicateProperties = false, RespectNullableAnnotations = true
            }) ?? throw new InvalidDataException("Empty routine definition.");
            return JsonSerializer.Serialize(draft with { Paused = true, Delivery = null, Workspace = null, CatchUp = false });
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid routine definition.");
        }
    }

    private static void QuiesceRoutines(SqliteTransaction write, string stagedHome)
    {
        using var stop = Query(write, """
            UPDATE routine_inbox SET delivered_at=(
                SELECT COALESCE(finished_at, started_at) FROM routine_runs WHERE id=run_id)
            WHERE run_id IN (SELECT id FROM routine_runs WHERE status='Running');
            UPDATE routine_runs SET status='Interrupted', finished_at=COALESCE(finished_at, started_at), cancel_requested=0
            WHERE status='Running';
            """);
        stop.ExecuteNonQuery();

        // A deleted or out-of-profile conversation must not become an inbox link.
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        string path = Path.Combine(stagedHome, "conversations.db");
        if (File.Exists(path))
        {
            using var db = Open(path, true);
            using var query = db.CreateCommand();
            query.CommandText = "SELECT id FROM sessions";
            using var rows = query.ExecuteReader();
            while (rows.Read()) sessions.Add(rows.GetString(0));
        }
        write.Connection!.CreateFunction("included_chat", (string id) => sessions.Contains(id));
        using var unlink = Query(write, "UPDATE routine_inbox SET session_id=NULL WHERE session_id IS NOT NULL AND NOT included_chat(session_id)");
        unlink.ExecuteNonQuery();
    }
}
