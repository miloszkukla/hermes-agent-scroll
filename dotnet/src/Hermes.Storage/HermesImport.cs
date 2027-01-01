using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    /// <summary>
    /// Copy the selected Hermes state.db snapshot into fresh local chats. Read-only
    /// SQLite mode sees committed WAL rows without migrating or repairing the source.
    /// No source config, credentials, approvals or system prompts are copied.
    /// </summary>
    public IReadOnlyList<SessionInfo> ImportHermes(string path, string? sessionId = null, bool restoreWorkspace = false) =>
        ReadHermes(path, sessionId, entries => Import(entries, restoreWorkspace, streamed: true));

    internal static int CountForMigration(string path, CancellationToken token) =>
        ReadHermes(path, null, entries => entries.Count(), token);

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
            "active", "compacted", "display_kind", "_compressed_summary", "message_uid"
        ]);
        if (!sessions.Contains("started_at"))
            throw new InvalidDataException("This is not a Hermes Agent state database.");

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
                string id = String(session, "id") ?? throw new InvalidDataException("Missing source session ID.");
                yield return new Incoming(session, SourceMessages(tx, messages, id));
            }
        }

        return read(Stream());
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

    private static IEnumerable<JsonElement> SourceMessages(SqliteTransaction tx, string[] columns, string id)
    {
        // A pre-compaction turn can have a carried copy in the live tail.
        // On current databases the UID identifies these copies without dropping
        // repeated user prompts that happen to have identical content.
        string copies = columns.Contains("message_uid") && columns.Contains("active") && columns.Contains("compacted")
            ? """
              AND NOT (m.active=0 AND m.compacted=1 AND m.message_uid IS NOT NULL AND m.message_uid<>''
                       AND EXISTS (SELECT 1 FROM messages live
                                   WHERE live.session_id=m.session_id AND live.message_uid=m.message_uid AND live.active=1))
              """
            : "";
        using var select = Command(tx, $"""
            SELECT {string.Join(',', columns)} FROM messages m
            WHERE session_id=$id {copies} ORDER BY id
            """, ("id", id));
        using var rows = select.ExecuteReader();
        while (rows.Read())
            yield return SourceRecord(rows);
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
