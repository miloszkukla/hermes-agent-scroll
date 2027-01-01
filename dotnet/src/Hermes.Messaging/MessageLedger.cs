using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Messaging;

/// <summary>
/// A single gateway owns this private journal. Queue before acknowledging an
/// event. After a crash never replay an uncertain model call or network send.
/// </summary>
internal sealed partial class MessageLedger : IDisposable
{
    private const int ApplicationId = 0x484D4731;
    internal sealed record Work(long Id, IncomingMessage Message, string? Reply, long? TransferRevision = null);
    private readonly FileStream _lease;
    private readonly SqliteConnection _db;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();

    internal int Interrupted { get; }
    internal string DatabasePath => _db.DataSource;

    internal MessageLedger(string path, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        path = Path.GetFullPath(path);
        using var admission = Hermes.Core.ProfileLedgerGuard.Enter(path);
        string directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        _lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            if (!File.Exists(path) && !OperatingSystem.IsWindows())
            {
                using var file = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }

            _db.Open();
            using var identity = Command("""
                SELECT application_id, user_version, EXISTS(SELECT 1 FROM sqlite_schema)
                FROM pragma_application_id, pragma_user_version;
                """);
            using (var row = identity.ExecuteReader())
            {
                row.Read();
                bool empty = row.GetInt32(0) == 0 && row.GetInt32(1) == 0 && !row.GetBoolean(2);
                if (!empty && (row.GetInt32(0) != ApplicationId || row.GetInt32(1) != 1))
                    throw new InvalidDataException("This file is not a supported Hermes messaging journal.");
            }
            using var initialize = Command($"""
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=FULL;
                PRAGMA application_id={ApplicationId};
                PRAGMA user_version=1;
                CREATE TABLE IF NOT EXISTS routes(scope TEXT PRIMARY KEY, session TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS route_history(
                    scope TEXT NOT NULL, session TEXT NOT NULL, title TEXT, title_key TEXT, selected INTEGER NOT NULL,
                    PRIMARY KEY(scope, session)
                );
                CREATE INDEX IF NOT EXISTS route_recent ON route_history(scope, selected DESC);
                INSERT OR IGNORE INTO route_history(scope,session,selected) SELECT scope,session,1 FROM routes;
                CREATE TABLE IF NOT EXISTS personalities(scope TEXT PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS model_choices(scope TEXT PRIMARY KEY, alias TEXT NOT NULL, fingerprint TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS delivery_preferences(
                    scope TEXT PRIMARY KEY, muted_until INTEGER, footer INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS cursors(source TEXT PRIMARY KEY, position TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS inbox(
                    id INTEGER PRIMARY KEY,
                    receipt TEXT UNIQUE NOT NULL,
                    platform TEXT NOT NULL,
                    bot TEXT NOT NULL,
                    lane TEXT,
                    state TEXT NOT NULL,
                    payload TEXT,
                    reply TEXT
                );
                CREATE INDEX IF NOT EXISTS pending ON inbox(platform, bot, id) WHERE state IN ('queued','ready');
                """);
            initialize.ExecuteNonQuery();
            RestoreTransferSchema();
            using var recover = Command("""
                UPDATE inbox SET state='interrupted', lane=NULL, payload=NULL, reply=NULL
                WHERE state IN ('running','sending') OR transfer_revision IS NOT NULL AND state IN ('queued','ready')
                """);
            RestoreLanes();
            Interrupted = recover.ExecuteNonQuery();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void RestoreLanes()
    {
        // Earlier journals stored the routing fields inside the pending payload.
        // Completed receipts have no payload and do not need a routing key.
        using var check = Command("SELECT count(*) FROM pragma_table_info('inbox') WHERE name='lane'");
        if ((long)check.ExecuteScalar()! == 0)
        {
            using var add = Command("ALTER TABLE inbox ADD COLUMN lane TEXT");
            add.ExecuteNonQuery();
        }
        using var index = Command("""
            CREATE INDEX IF NOT EXISTS active_routes ON inbox(platform,bot,lane)
            WHERE state IN ('queued','ready','running','sending')
            """);
        index.ExecuteNonQuery();
        var repairs = new List<(long Id, string Lane)>();
        using var find = Command("SELECT id,payload FROM inbox WHERE state IN ('queued','ready') AND lane IS NULL");
        using (var rows = find.ExecuteReader())
            while (rows.Read())
                repairs.Add((rows.GetInt64(0), ChatControl.Lane(JsonSerializer.Deserialize<IncomingMessage>(rows.GetString(1))!)));
        foreach (var (id, lane) in repairs)
        {
            using var update = Command("UPDATE inbox SET lane=$lane WHERE id=$id", ("lane", lane), ("id", id));
            update.ExecuteNonQuery();
        }
    }

    internal bool Enqueue(IncomingMessage message, bool interruptReset = false, string? pauseReply = null)
    {
        lock (_gate)
        {
            string? control = ChatControl.Read(message, out var request, out var option);
            if (control == ChatControl.Start) return Ignore(message, "start");
            string? replyAtAdmission = pauseReply;
            DeliveryPreferences? change = null;
            if (control is null or ChatControl.Mute or ChatControl.Footer || request?.Command == MessagingCommand.Retry)
            {
                long now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
                var preferences = Preferences(message.ScopeId, now);
                if (control == null && preferences.Muted) return Ignore(message, "muted");
                if (pauseReply == null && control is ChatControl.Mute or ChatControl.Footer)
                {
                    var decision = preferences.Decide(control, option, now);
                    replyAtAdmission = decision.Reply;
                    if (decision.State != preferences) change = decision.State;
                    message = message with { Text = "[preference]" };
                }
                else if (pauseReply == null && preferences.Footer)
                    message = message with { ShowFooter = true };
            }
            bool stop = pauseReply == null && control == ChatControl.Stop;
            bool barrier = stop || pauseReply == null && control == ChatControl.Reset;
            bool transfer = control == TransferControl.Command;
            interruptReset &= pauseReply == null && control == ChatControl.Reset;
            // Record the decision with the receipt. A restart or operator resume before this
            // lane drains must never dispatch the withheld prompt or download the voice note.
            if (pauseReply != null && !transfer)
                message = message with
                {
                    Text = "[paused]",
                    Voice = message.Voice is { } note ? new TelegramVoice("", "", null, note.RouteId) : null
                };
            using var transaction = barrier || change != null ? _db.BeginTransaction() : null;
            using var insert = Command("""
                INSERT INTO inbox(receipt, platform, bot, lane, state, payload, reply, transfer_revision, transfer_at)
                VALUES($receipt, $platform, $bot, $lane, CASE WHEN $reply IS NULL THEN 'queued' ELSE 'ready' END,
                    $payload, $reply, $revision, $at)
                ON CONFLICT(receipt) DO NOTHING
                """, ("receipt", message.Receipt), ("platform", message.Platform),
                ("bot", message.BotId), ("lane", ChatControl.Lane(message)), ("payload", JsonSerializer.Serialize(message)),
                ("reply", (object?)replyAtAdmission ?? DBNull.Value),
                ("revision", transfer ? Revision(message.ScopeId) : DBNull.Value),
                ("at", transfer ? _clock.GetUtcNow().ToUnixTimeMilliseconds() : DBNull.Value));
            insert.Transaction = transaction;
            if (insert.ExecuteNonQuery() == 0)
                return false;
            if (transaction == null)
                return true;
            if (barrier)
            {
                Advance(message.ScopeId, transaction);
                if (!stop && !interruptReset)
                {
                    transaction.Commit();
                    return true;
                }
            }
            if (change is { } updated)
            {
                // Only a new receipt can toggle a preference. The acknowledgement survives a restart with it.
                SavePreferences(message.ScopeId, updated, transaction);
                transaction.Commit();
                return true;
            }

            using var withdraw = Command("""
                UPDATE inbox SET state='stopped',lane=NULL,payload=NULL,reply=NULL
                WHERE platform=$platform AND bot=$bot AND lane=$lane AND state IN ('queued','ready','running','sending')
                      AND receipt<>$receipt
                """, ("platform", message.Platform), ("bot", message.BotId), ("lane", message.ScopeId), ("receipt", message.Receipt));
            withdraw.Transaction = transaction;
            string reply = withdraw.ExecuteNonQuery() == 0 ? ChatControl.Idle : ChatControl.Stopped;
            if (!stop)
            {
                // The reset stays queued on its original route. Only an authorized, successful
                // creation may bind the replacement and reset the model at Ready.
                transaction.Commit();
                return true;
            }
            using var acknowledge = Command("UPDATE inbox SET state='ready',reply=$reply WHERE receipt=$receipt",
                ("receipt", message.Receipt), ("reply", reply));
            acknowledge.Transaction = transaction;
            acknowledge.ExecuteNonQuery();
            transaction.Commit();
            return true;
        }
    }

    internal Work? Take(string platform, string bot, IReadOnlyCollection<string>? active = null)
    {
        lock (_gate)
        {
            string filter = active is { Count: > 0 } ? " AND lane NOT IN (" +
                string.Join(',', Enumerable.Range(0, active.Count).Select(i => "$busy" + i)) + ")" : "";
            using var next = Command($"""
                UPDATE inbox SET state=CASE state WHEN 'queued' THEN 'running' ELSE 'sending' END
                WHERE id=(SELECT id FROM inbox WHERE platform=$platform AND bot=$bot
                          AND state IN ('queued','ready'){filter} ORDER BY id LIMIT 1)
                RETURNING id, payload, reply, transfer_revision
                """, ("platform", platform), ("bot", bot));
            int index = 0;
            if (active != null)
                foreach (string key in active)
                    next.Parameters.AddWithValue("$busy" + index++, key);
            using var row = next.ExecuteReader();
            if (!row.Read())
                return null;
            return new Work(row.GetInt64(0), JsonSerializer.Deserialize<IncomingMessage>(row.GetString(1))!,
                row.IsDBNull(2) ? null : row.GetString(2), row.IsDBNull(3) ? null : row.GetInt64(3));
        }
    }

    internal void Ready(long id, string reply, string? session = null, string? personality = null,
        MessagingModelSelection? model = null, string? title = null)
    {
        lock (_gate)
        {
            // A concurrent /stop withdraws this row before an uncooperative
            // callback returns. Only a live row can select a branch, model or style.
            using var transaction = session != null || personality != null || model != null ? _db.BeginTransaction() : null;
            using var command = Command("UPDATE inbox SET state='ready', reply=$reply WHERE id=$id AND state='running' AND transfer_revision IS NULL RETURNING lane",
                ("id", id), ("reply", reply));
            command.Transaction = transaction;
            if (command.ExecuteScalar() is not string scope || transaction == null)
                return;
            if (session != null) Bind(scope, session, transaction, title);
            if (personality != null)
            {
                using var change = Command("""
                    INSERT INTO personalities(scope,name) VALUES($scope,$name)
                    ON CONFLICT(scope) DO UPDATE SET name=excluded.name
                    """, ("scope", scope), ("name", personality));
                change.Transaction = transaction;
                change.ExecuteNonQuery();
            }
            if (model != null)
            {
                using var change = model == MessagingModelSelection.Reset
                    ? Command("DELETE FROM model_choices WHERE scope=$scope", ("scope", scope))
                    : Command("""
                        INSERT INTO model_choices(scope,alias,fingerprint) VALUES($scope,$alias,$fingerprint)
                        ON CONFLICT(scope) DO UPDATE SET alias=excluded.alias, fingerprint=excluded.fingerprint
                        """, ("scope", scope), ("alias", model.Alias), ("fingerprint", model.Fingerprint));
                change.Transaction = transaction;
                change.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    internal void Finish(long id, string outcome)
    {
        lock (_gate)
        {
            using var command = Command("UPDATE inbox SET state=$state, lane=NULL, payload=NULL, reply=NULL WHERE id=$id AND state IN ('running','sending')",
                ("id", id), ("state", outcome));
            command.ExecuteNonQuery();
        }
    }

    internal string? GetRoute(string scope)
    {
        lock (_gate)
        {
            using var query = Command("SELECT session FROM routes WHERE scope=$scope", ("scope", scope));
            return query.ExecuteScalar() as string;
        }
    }

    internal string? GetPersonality(string scope)
    {
        lock (_gate)
        {
            using var query = Command("SELECT name FROM personalities WHERE scope=$scope", ("scope", scope));
            return query.ExecuteScalar() as string;
        }
    }

    internal MessagingModelSelection? GetModel(string scope)
    {
        lock (_gate)
        {
            using var query = Command("SELECT alias, fingerprint FROM model_choices WHERE scope=$scope", ("scope", scope));
            using var row = query.ExecuteReader();
            return row.Read() ? new(row.GetString(0), row.GetString(1)) : null;
        }
    }

    internal void Bind(string scope, string session, SqliteTransaction? transaction = null, string? title = null)
    {
        lock (_gate)
        {
            using var local = transaction == null ? _db.BeginTransaction() : null;
            using var upsert = Command("""
                INSERT INTO routes(scope,session) VALUES($scope,$session)
                ON CONFLICT(scope) DO UPDATE SET session=excluded.session
                """, ("scope", scope), ("session", session));
            upsert.Transaction = local ?? transaction;
            upsert.ExecuteNonQuery();
            using var history = Command("""
                INSERT INTO route_history(scope,session,title,title_key,selected)
                VALUES($scope,$session,$title,$key,(SELECT COALESCE(MAX(selected),0)+1 FROM route_history WHERE scope=$scope))
                ON CONFLICT(scope,session) DO UPDATE SET selected=excluded.selected,
                    title=COALESCE(excluded.title,title), title_key=COALESCE(excluded.title_key,title_key)
                """, ("scope", scope), ("session", session), ("title", (object?)title ?? DBNull.Value),
                ("key", (object?)title?.ToUpperInvariant() ?? DBNull.Value));
            history.Transaction = local ?? transaction;
            history.ExecuteNonQuery();
            Advance(scope, (local ?? transaction)!);
            local?.Commit();
        }
    }

    internal string? GetCursor(string source)
    {
        lock (_gate)
        {
            using var query = Command("SELECT position FROM cursors WHERE source=$source", ("source", source));
            return query.ExecuteScalar() as string;
        }
    }

    internal void SetCursor(string source, string position)
    {
        lock (_gate)
        {
            using var upsert = Command("""
                INSERT INTO cursors(source,position) VALUES($source,$position)
                ON CONFLICT(source) DO UPDATE SET position=excluded.position
                """, ("source", source), ("position", position));
            upsert.ExecuteNonQuery();
        }
    }

    private SqliteCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue("$" + key, value);
        return command;
    }

    public void Dispose()
    {
        _db.Dispose();
        _lease.Dispose();
    }
}
