using System.Text.Json;
using Hermes.Core;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    // Match the nearest assistant batch, not a call id from an unrelated earlier
    // turn. Visible rows survive compaction. Large attachments stay in SQLite.
    internal T? LatestToolSnapshot<T>(string id, string field, Func<ToolCall, string, T?> parse) where T : class =>
        Read(tx =>
        {
            using var select = Command(tx, """
                SELECT m.tool_call_id, m.content, (
                    SELECT a.tool_calls FROM messages a
                    WHERE a.session_id=m.session_id AND a.visible=1 AND a.id<m.id AND a.role<>'tool'
                    ORDER BY a.id DESC LIMIT 1
                )
                FROM messages m JOIN sessions s ON s.id=m.session_id
                WHERE s.profile=$profile AND m.session_id=$id AND m.visible=1 AND m.role='tool'
                  AND m.is_error=0 AND m.tool_call_id IS NOT NULL AND m.tool_call_id<>''
                  AND octet_length(m.content)<=8388608 AND instr(m.content,$field)>0
                ORDER BY m.id DESC
                """, ("profile", Profile), ("id", id), ("field", "\"" + field + "\""));
            using var row = select.ExecuteReader();
            while (row.Read())
            {
                if (row.IsDBNull(2)) continue;
                try
                {
                    var calls = JsonSerializer.Deserialize<ToolCall[]>(row.GetString(2));
                    var callId = row.GetString(0);
                    var batch = calls?.Where(call => call?.Id == callId).Take(2).ToArray();
                    if (batch is [var call] && parse(call, row.GetString(1)) is { } snapshot)
                        return snapshot;
                }
                catch (JsonException)
                {
                    // Imported receipts can be truncated. Keep looking for a complete one.
                }
            }
            return null;
        });
}
