using Microsoft.Data.Sqlite;

namespace Hermes.Server;

internal sealed record SteerMark(int Offset, string? Retry, string? Signature);

internal sealed record TurnState(
    string Id, TurnKind Kind, string Session, string Model, long Created,
    string Status = "in_progress", string Text = "", long Input = 0, long Output = 0,
    long Sequence = 0, string? Error = null, SteerMark[]? Steers = null, string? StreamText = null,
    string? Delivery = null, bool WasQueued = false, bool Promoted = false,
    string? Reason = null, string? SteerEvidence = null)
{
    internal string MessageId => "msg_" + Id[(Id.IndexOfAny(['_', '-']) + 1)..];
    internal string PublicStatus => Status is "in_progress" or "steering" ? "running" : Status;
    internal object Usage => new { input_tokens = Input, output_tokens = Output, total_tokens = Input + Output };
    internal object ChatUsage => new { prompt_tokens = Input, completion_tokens = Output, total_tokens = Input + Output };
}

/// <summary>
/// One HTTP host holds the profile's registry lease. Calls are serialized by TurnService.
/// Record admissions before dispatch to avoid reissuing an uncertain turn on restart.
/// </summary>
internal sealed class TurnLedger : IDisposable
{
    private readonly SqliteConnection _db;

    internal TurnLedger(string home)
    {
        var path = Path.Combine(home, "api-turns.db");
        using var admission = Hermes.Core.ProfileLedgerGuard.Enter(path);
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("The HTTP turn database cannot be a symbolic link.");
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            _db.Open();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var schema = Command("""
                CREATE TABLE IF NOT EXISTS turns(
                    id TEXT PRIMARY KEY, session TEXT NOT NULL, created INTEGER NOT NULL,
                    retry TEXT UNIQUE, signature TEXT, snapshot TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS by_session ON turns(session);
                CREATE INDEX IF NOT EXISTS by_creation ON turns(created);
                CREATE TABLE IF NOT EXISTS conversations(
                    name TEXT PRIMARY KEY, session TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS webhook_receipts(
                    identity TEXT PRIMARY KEY, created INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS webhook_expiry ON webhook_receipts(created);
                UPDATE turns SET snapshot=json_set(snapshot,'$.Status','failed','$.Reason','not_dispatched',
                    '$.Error','The server restarted before this queued turn was dispatched.')
                WHERE json_extract(snapshot,'$.Status')='queued';
                UPDATE turns SET snapshot=json_set(snapshot,'$.Status','failed','$.Reason','delivery_uncertain',
                    '$.SteerEvidence','unknown','$.Error','The server restarted before guidance delivery was confirmed.')
                WHERE json_extract(snapshot,'$.Status')='steering';
                UPDATE turns SET snapshot=json_set(snapshot,'$.Status','failed','$.Reason','execution_uncertain',
                    '$.Error','The server restarted before the turn finished.')
                WHERE json_extract(snapshot,'$.Status')='in_progress';
                """);
            schema.ExecuteNonQuery();
            Prune();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private SqliteCommand Command(string sql, params (string Key, object? Value)[] values)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue("$" + key, value ?? DBNull.Value);
        return command;
    }

    internal string? Lookup(string key)
    {
        using var read = Command("SELECT session FROM conversations WHERE name=$key", ("key", ApiInput.Hash(key)));
        return read.ExecuteScalar() as string;
    }

    internal void Remember(string key, string session)
    {
        using var write = Command("INSERT OR REPLACE INTO conversations(name,session) VALUES($key,$session)",
            ("key", ApiInput.Hash(key)), ("session", session));
        write.ExecuteNonQuery();
    }

    internal TurnState? Get(string id)
    {
        using var read = Command("SELECT snapshot FROM turns WHERE id=$id AND created >= $after",
            ("id", id), ("after", Cutoff));
        return read.ExecuteScalar() is string json ? JsonSerializer.Deserialize<TurnState>(json) : null;
    }

    internal TurnState? Retry(string retryKey, string signature)
    {
        using var read = Command("SELECT snapshot,signature FROM turns WHERE retry=$retry", ("retry", retryKey));
        using var row = read.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(1) != signature)
            throw new ApiError("This idempotency key already describes a different request.", 409, "idempotency_conflict");
        return JsonSerializer.Deserialize<TurnState>(row.GetString(0));
    }

    internal bool SeenWebhook(string identity)
    {
        using var read = Command("SELECT 1 FROM webhook_receipts WHERE identity=$key", ("key", identity));
        return read.ExecuteScalar() is not null;
    }

    internal void Admit(TurnState state, string? retry, string? signature, string? webhook = null)
    {
        // Deleting an API chat must not make its signed delivery replayable.
        // Commit the independent receipt and the turn together before dispatch.
        using var transaction = webhook is null ? null : _db.BeginTransaction();
        if (webhook != null)
        {
            using var receipt = Command("INSERT INTO webhook_receipts(identity,created) VALUES($key,$created)",
                ("key", webhook), ("created", state.Created));
            receipt.Transaction = transaction;
            receipt.ExecuteNonQuery();
        }
        using var write = Command("""
            INSERT INTO turns(id,session,created,retry,signature,snapshot)
            VALUES($id,$session,$created,$retry,$signature,$snapshot)
            """, ("id", state.Id), ("session", state.Session), ("created", state.Created), ("retry", retry),
            ("signature", signature), ("snapshot", JsonSerializer.Serialize(state)));
        write.Transaction = transaction;
        if (write.ExecuteNonQuery() != 1)
            throw new ApiError("The turn could not be recorded.", 503, "storage_unavailable", "server_error");
        transaction?.Commit();
    }

    internal void Finish(TurnState state)
    {
        using var write = Command("UPDATE turns SET snapshot=$snapshot WHERE id=$id",
            ("snapshot", JsonSerializer.Serialize(state)), ("id", state.Id));
        if (write.ExecuteNonQuery() != 1) throw new InvalidDataException("Missing turn receipt.");
    }

    internal void Delete(string id)
    {
        using var erase = Command("DELETE FROM turns WHERE id=$id", ("id", id));
        erase.ExecuteNonQuery();
    }

    internal void Forget(string session)
    {
        using var erase = Command("""
            DELETE FROM turns WHERE session=$session;
            DELETE FROM conversations WHERE session=$session;
            """, ("session", session));
        erase.ExecuteNonQuery();
    }

    private static long Cutoff => DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeSeconds();

    internal void Prune()
    {
        using var erase = Command("""
            DELETE FROM turns WHERE created < $cutoff AND json_extract(snapshot,'$.Status') NOT IN ('in_progress','queued','steering');
            DELETE FROM webhook_receipts WHERE created < $cutoff;
            """, ("cutoff", Cutoff));
        erase.ExecuteNonQuery();
    }

    public void Dispose() => _db.Dispose();
}
