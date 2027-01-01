using Hermes.Core;

namespace Hermes.Storage;

public enum SavedContent { Code, Web }
public sealed record SavedContentPage(IReadOnlyList<ChatMessage> Messages, long? Before, IReadOnlyList<long> Oversized);

public sealed partial class SessionStore
{
    /// <summary>Newest saved code or web candidates for the reader, without unrelated messages, private fields or media.</summary>
    public SavedContentPage ReadSavedContent(string id, SavedContent kind, long? before = null, CancellationToken token = default)
    {
        const int limit = 64;
        const int budget = 3 * 1024 * 1024;
        if (before is <= 0) throw new ArgumentOutOfRangeException(nameof(before));
        var filter = kind switch
        {
            SavedContent.Web => "m.role='tool' AND m.is_error=0 AND (m.tool_name IN ('web_extract', 'web_search') OR m.tool_name GLOB 'browser_*')",
            SavedContent.Code => "m.role='assistant' AND (instr(m.content,'~~~') OR instr(m.content,char(96,96,96)))",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return ReadTranscript(token, tx =>
        {
            using var select = Command(tx, $"""
                SELECT m.id, m.role, octet_length(m.content), CASE WHEN octet_length(m.content)<=$bytes THEN m.content END,
                       CASE WHEN octet_length(m.tool_name)<=256 THEN m.tool_name END
                FROM messages m JOIN sessions s ON s.id=m.session_id
                WHERE s.profile=$profile AND m.session_id=$id AND m.visible=1 AND m.id<$before AND {filter}
                ORDER BY m.id DESC LIMIT $limit
                """, ("id", id), ("profile", Profile), ("before", before ?? long.MaxValue), ("bytes", budget), ("limit", limit + 1));
            using var rows = select.ExecuteReader();
            List<ChatMessage> messages = [];
            List<long> oversized = [];
            long remaining = budget, last = 0;
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                long bytes = rows.GetInt64(2);
                if (messages.Count + oversized.Count == limit || bytes <= budget && bytes > remaining)
                    return new SavedContentPage(messages, last, oversized);
                last = rows.GetInt64(0);
                if (bytes > budget || kind == SavedContent.Web && bytes > 480_000)
                {
                    oversized.Add(last);
                    continue;
                }
                remaining -= bytes;
                messages.Add(new(rows.GetString(1), rows.GetString(3), ToolName: Text(rows, 4), Sequence: last));
            }
            return new SavedContentPage(messages, null, oversized);
        });
    }
}
