using System.Globalization;

namespace Hermes.Messaging;

internal sealed partial class MessageLedger
{
    // The transcript store auto-titles from the first prompt. Only user-supplied names and
    // committed selections in this route may appear in a messaging reply.
    private sealed record Entry(string Id, string? Title)
    {
        internal string Label => (Title ?? "Untitled chat") + (Guid.TryParseExact(Id, "N", out _) ? $" · {Id}" : "");
    }

    internal string Title(string scope, string? current)
    {
        if (current == null) return "Send a message or use /title NAME to start a chat.";
        lock (_gate)
        {
            using var query = Command("SELECT title FROM route_history WHERE scope=$scope AND session=$session",
                ("scope", scope), ("session", current));
            return "Current · " + new Entry(current, query.ExecuteScalar() as string).Label;
        }
    }

    internal (string? Target, string? Reply) Resume(string scope, string? current, string argument)
    {
        bool full = false, search = false;
        var words = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(word => word.StartsWith("--", StringComparison.Ordinal) &&
            !word.Equals("--full", StringComparison.OrdinalIgnoreCase)))
            return (null, "Only conversations from this sender, bot, chat and thread are available.");
        int index = 0;
        while (index < words.Length)
        {
            var word = words[index].ToLowerInvariant();
            if (word is "all")
                return (null, "Only conversations from this sender, bot, chat and thread are available.");
            if (word is "full" or "--full") full = true;
            else if (word is "search" or "find")
            {
                search = true;
                index++;
                break;
            }
            else if (word is not ("list" or "ls" or "browse")) break;
            index++;
        }
        string value = string.Join(' ', words[index..]);
        if (search && value.Length == 0) return (null, "Use /resume search WORD to find a name or ID.");
        bool number = !search && value.Length != 0 && value.All(char.IsAsciiDigit);
        bool exact = !search && !number && value.Length != 0;
        if (value.Length >= 2 && (value[0], value[^1]) is ('"', '"') or ('\'', '\'') or ('<', '>') or ('[', ']'))
            value = value[1..^1].Trim();
        if ((exact || search) && value.Length == 0) return (null, "Supply a conversation name or ID.");
        var entries = Entries(scope, current, full, search, exact, value);

        if (number)
        {
            var choices = entries.Where(row => row.Id != current).ToArray();
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int pick) ||
                pick < 1 || pick > choices.Length)
                return (null, "That number isn't in this list. Use /resume or /resume full to check.");
            return Select(choices[pick - 1]);
        }
        if (exact)
        {
            if (entries.Count == 0) return (null, "No matching conversation is available here.");
            if (entries.Count > 1 && !entries[0].Id.Equals(value, StringComparison.OrdinalIgnoreCase))
                return (null, "Several conversations have that name. Use /resume search NAME and choose an ID.");
            return Select(entries[0]);
        }
        if (entries.Count == 0)
            return (null, search ? "No matching conversation is available here." : "No conversations yet. Use /new NAME to begin.");

        // A search result number would refer to a different position in the ordinary listing.
        var lines = new List<string>();
        int count = 0;
        foreach (var row in entries)
        {
            string mark = row.Id == current ? "Current · " : search ? "• " : $"{++count}. ";
            lines.Add(mark + row.Label);
        }
        if (search) lines.Add("Use /resume ID to open a match.");
        else
        {
            if (count > 0) lines.Add($"Use /resume {(full ? "full " : "")}1 or /resume NAME to switch.");
            if (!full) lines.Add("Use /resume full to include untitled chats.");
        }
        return (null, string.Join('\n', lines));

        (string?, string?) Select(Entry entry) => entry.Id == current
            ? (null, "That conversation is already open.") : (entry.Id, null);
    }

    private List<Entry> Entries(string scope, string? current, bool full, bool search, bool exact, string value)
    {
        lock (_gate)
        {
            string condition = exact ? "(session=$id OR title_key=$key)" :
                search ? "(instr(title_key,$key)>0 OR instr(session,$id)>0)" :
                full ? "1" : "(session=$current OR title IS NOT NULL)";
            using var query = Command($"""
                SELECT session,title FROM route_history WHERE scope=$scope AND {condition}
                ORDER BY (session=$id) DESC, selected DESC, session LIMIT 10
                """, ("scope", scope), ("id", search || exact ? value.ToLowerInvariant() : ""));
            if (search || exact) query.Parameters.AddWithValue("$key", value.ToUpperInvariant());
            else if (!full) query.Parameters.AddWithValue("$current", current ?? "");
            var result = new List<Entry>();
            using var rows = query.ExecuteReader();
            while (rows.Read())
                result.Add(new Entry(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1)));
            return result;
        }
    }
}
