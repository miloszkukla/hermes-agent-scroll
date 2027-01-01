using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    /// <summary>
    /// Copy the selected Hermes state.db snapshot into fresh local chats. Open only
    /// a private copy so even WAL readers cannot create a sidecar in the source.
    /// No source config, credentials, approvals or system prompts are copied.
    /// </summary>
    public IReadOnlyList<SessionInfo> ImportHermes(string path, string? sessionId = null, bool restoreWorkspace = false)
    {
        if (_databasePath != null && DatabaseIdentity.Read(Path.GetFullPath(path)) == _identity)
            throw new InvalidDataException("Choose the original Hermes state.db, separate from the native database.");
        using var snapshot = HermesSnapshot.Capture(path);
        return ReadHermes(snapshot.Database, sessionId, entries => Import(entries, restoreWorkspace, streamed: true));
    }

    internal static int CountForMigration(string path, Func<string, string> redact, CancellationToken token) =>
        ReadHermes(path, null, entries =>
        {
            // Validate the same projection Apply will consume, without creating
            // a native database, storing unredacted content or executing tools.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (!ids.Add(String(entry.Session, "id")!))
                    throw new InvalidDataException("Duplicate session ID.");
                Time(entry.Session, "started_at");
                Time(entry.Session, "last_activity_at");
                foreach (var row in entry.Messages)
                {
                    token.ThrowIfCancellationRequested();
                    ParseMessage(row, redact);
                }
            }
            return ids.Count;
        }, token);

    internal IReadOnlyList<SessionInfo> ImportForMigration(string path, Func<string, string> redact, CancellationToken token) =>
        ReadHermes(path, null, entries => Import(entries, restoreWorkspace: false, streamed: true,
            redact: redact, token: token), token);

    private static T ReadHermes<T>(string path, string? sessionId, Func<IEnumerable<Incoming>, T> read,
        CancellationToken token = default)
    {
        string file = Path.GetFullPath(path);
        if (!File.Exists(file))
            throw new FileNotFoundException("Choose a Hermes state.db file.", file);
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        source.Open();
        using var setup = source.CreateCommand();
        setup.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;";
        setup.ExecuteNonQuery();
        using var tx = source.BeginTransaction(deferred: true);
        var sessions = Columns(tx, "sessions", ["id"], [
            "title", "model", "cwd", "started_at", "last_activity_at", "input_tokens",
            "output_tokens", "archived", "pinned", "hidden", "parent_session_id"
        ]);
        var messages = Columns(tx, "messages", ["id", "session_id", "role", "content"], [
            "timestamp", "tool_calls", "tool_call_id", "tool_name", "reasoning", "reasoning_content",
            "active", "compacted", "display_kind", "_compressed_summary", "message_uid",
            "display_metadata", "display_order", "absorbed_message_uids"
        ]);
        if (!sessions.Contains("started_at"))
            throw new InvalidDataException("This is not a Hermes Agent state database.");

        int ordinal = 0;
        long? message = null;
        IEnumerable<Incoming> Stream()
        {
            using var select = Command(tx, $"""
                SELECT {string.Join(',', sessions)} FROM sessions
                WHERE ($id IS NULL OR id=$id) ORDER BY started_at, id
                """, ("id", sessionId));
            using var rows = select.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var session = SourceRecord(rows);
                if (Flag(session, "hidden"))
                    continue;
                ordinal++;
                message = null;
                if (String(session, "id") is not { Length: > 0 } id)
                    throw new InvalidDataException("Missing source session ID.");
                yield return new Incoming(session, SourceMessages(tx, messages, id, key => message = key, token));
            }
        }

        try { return read(Stream()); }
        catch (Exception ex) when (ordinal > 0 && ex is InvalidDataException or JsonException or FormatException or OverflowException)
        {
            string where = message == null ? "" : $", message row {message}";
            throw new InvalidDataException($"Invalid conversation {ordinal}{where} in state.db. Check the source or exclude sessions.");
        }
    }

    private static string[] Columns(SqliteTransaction tx, string table, string[] required, string[] optional)
    {
        using var verify = Command(tx, "SELECT sql FROM sqlite_schema WHERE name=$name AND type='table'", ("name", table));
        if (verify.ExecuteScalar() is not string sql || !sql.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The source has no Hermes {table} table.");
        using var schema = Command(tx, $"PRAGMA table_info({table})");
        using var rows = schema.ExecuteReader();
        var available = new HashSet<string>();
        while (rows.Read())
            available.Add(rows.GetString(1));
        if (!required.All(available.Contains))
            throw new InvalidDataException($"The source {table} table lacks required fields.");
        // Only fixed, known column names ever enter the SQL text.
        return [.. required, .. optional.Where(available.Contains)];
    }

    private static IEnumerable<ImportMessage> SourceMessages(SqliteTransaction tx, string[] columns, string id,
        Action<long> current, CancellationToken token)
    {
        var metadata = columns.Where(c => c is "id" or "role" or "timestamp" or "active" or "compacted" or "display_kind"
            or "_compressed_summary" or "message_uid" or "display_metadata" or "display_order" or "absorbed_message_uids");
        var projection = new ImportProjection();
        using (var scan = Command(tx, $"SELECT {string.Join(',', metadata)} FROM messages WHERE session_id=$id ORDER BY id", ("id", id)))
        using (var rows = scan.ExecuteReader())
        {
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                long key = rows.GetInt64(0);
                current(key);
                projection.Add(key, SourceRecord(rows));
            }
        }

        // Fetch selected bodies in small pages. In particular, never decode a
        // withdrawn, private or superseded row's JSON or media payload.
        string fields = string.Join(',', columns.Where(c => c is not ("display_metadata" or "absorbed_message_uids" or "display_order"))
            .Select(c => "m." + c));
        using var select = Command(tx, $"""
            SELECT {fields} FROM json_each($keys) slot JOIN messages m ON m.id=slot.value
            WHERE m.session_id=$id ORDER BY slot.key
            """, ("id", id), ("keys", ""));
        foreach (var page in projection.Keys().Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            select.Parameters["$keys"].Value = JsonSerializer.Serialize(page.Select(row => row.Key));
            using var rows = select.ExecuteReader();
            int count = 0;
            while (rows.Read())
            {
                current(rows.GetInt64(0));
                if (count >= page.Length || page[count].Key != rows.GetInt64(0))
                    throw new InvalidDataException("Inconsistent source message identities.");
                yield return new(SourceRecord(rows), page[count++].Earliest);
            }
            if (count != page.Length) throw new InvalidDataException("Missing source message.");
        }
    }

    private static JsonElement SourceRecord(SqliteDataReader row)
    {
        var record = new Dictionary<string, object?>(row.FieldCount);
        for (int i = 0; i < row.FieldCount; i++)
        {
            if (row.IsDBNull(i))
                continue;
            string name = row.GetName(i);
            object value = row.GetValue(i);
            if (name == "content")
            {
                if (value is byte[] bytes)
                    value = Encoding.UTF8.GetString(bytes);
                // Hermes reserves this prefix for structured text and media parts.
                const string prefix = "\0json:";
                if (value is string text && text.StartsWith(prefix, StringComparison.Ordinal))
                    value = JsonElement.Parse(text.AsSpan(prefix.Length));
            }
            record.Add(name, value);
        }
        return JsonSerializer.SerializeToElement(record);
    }
}
