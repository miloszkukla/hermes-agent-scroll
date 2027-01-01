using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private static string AutomationText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > 4000)
            throw new ArgumentException("Text must fit within 4,000 characters.");
        string clean = text.ReplaceLineEndings("\n").Trim();
        if (clean.Any(c => char.IsControl(c) && c is not ('\n' or '\t') ||
            c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            throw new ArgumentException("Use readable text for the goal or loop.");
        return clean;
    }

    private static bool HasHeldInput(SqliteTransaction tx, string id)
    {
        using var select = Command(tx, "SELECT 1 FROM queued_inputs WHERE session_id=$id LIMIT 1", ("id", id));
        return select.ExecuteScalar() != null;
    }

    private static long AutomationTail(SqliteTransaction tx, string id)
    {
        // A hidden handoff inserted between decisions also changes the next turn's context.
        // Read both ends of the transcript index without loading any message content.
        using var select = Command(tx, """
            SELECT MAX(
                COALESCE((SELECT MAX(id) FROM messages WHERE session_id=$id AND visible=1),0),
                COALESCE((SELECT MAX(id) FROM messages WHERE session_id=$id AND visible=0),0)
            )
            """, ("id", id));
        return (long)select.ExecuteScalar()!;
    }

    private static bool CurrentAnswer(SqliteTransaction tx, string id, long boundary, long answer)
    {
        if (answer <= boundary || AutomationTail(tx, id) != answer) return false;
        using var read = Command(tx, """
            SELECT 1 FROM messages WHERE session_id=$id AND id=$answer AND visible=1 AND role='assistant'
                AND (tool_calls IS NULL OR tool_calls='[]') AND is_error=0
                AND NOT EXISTS(
                    SELECT 1 FROM messages WHERE session_id=$id AND visible=1 AND id>$start AND id<$answer
                        AND role='assistant' AND (tool_calls IS NULL OR tool_calls='[]')
                )
            """, ("id", id), ("answer", answer), ("start", boundary));
        return read.ExecuteScalar() != null;
    }
}
