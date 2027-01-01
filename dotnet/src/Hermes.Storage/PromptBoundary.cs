using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // A branch rebuilds its prefix from display rows. An in-place API rewind keeps the compacted replay.
    // In both cases the last tool batch before the cut must be complete, including parallel results.
    private static void CheckPromptBoundary(SqliteTransaction tx, string id, long target, bool activeOnly,
        bool includeTarget = false)
    {
        static InvalidOperationException Incomplete() => new("This prompt would split an incomplete tool exchange.");
        string active = activeOnly ? " AND active=1" : "";
        using var next = Command(tx, $"""
            SELECT role FROM messages WHERE session_id=$id AND visible=1 AND id>$target{active} ORDER BY id LIMIT 1
            """, ("id", id), ("target", target));
        if (next.ExecuteScalar() as string == "tool") throw Incomplete();
        using var previous = Command(tx, $"""
            SELECT id, role, CASE WHEN octet_length(tool_call_id)<=4096 THEN tool_call_id END,
                   COALESCE(octet_length(tool_calls),0)
            FROM messages WHERE session_id=$id AND visible=1 AND id{(includeTarget ? "<=" : "<")}$target{active}
            ORDER BY id DESC LIMIT 1025
            """, ("id", id), ("target", target));
        using var row = previous.ExecuteReader();
        var results = new HashSet<string>(StringComparer.Ordinal);
        while (row.Read())
        {
            if (row.GetString(1) == "tool")
            {
                if (Text(row, 2) is not { Length: > 0 } key || !results.Add(key)) throw Incomplete();
                continue;
            }

            if (row.GetInt64(3) != 0)
            {
                if (row.GetString(1) != "assistant" || row.GetInt64(3) > 8 * 1024 * 1024) throw Incomplete();
                using var calls = Command(tx, """
                    SELECT json_extract(j.value,'$.Id')
                    FROM messages m, json_each(m.tool_calls) j WHERE m.id=$sequence
                    """, ("sequence", row.GetInt64(0)));
                try
                {
                    using var call = calls.ExecuteReader();
                    while (call.Read())
                        if (Text(call, 0) is not { Length: > 0 } callId || !results.Remove(callId)) throw Incomplete();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_ERROR) { throw Incomplete(); }
            }
            break;
        }
        if (results.Count != 0) throw Incomplete();
    }
}
