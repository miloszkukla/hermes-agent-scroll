using System.Collections.ObjectModel;
using System.Text;
using Hermes.Context;
using Hermes.Routines;
using Hermes.Tools;

namespace Hermes.Application;

/// <summary>Find one template or show the matching choices. The parser never creates or runs a job.</summary>
public sealed record BlueprintCommand(string Query, IReadOnlyList<AutomationBlueprint> Candidates,
    IReadOnlyDictionary<string, string> Values)
{
    public static BlueprintCommand Parse(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Length > 16384 || argument.Any(FileAccessPolicy.UnsafeControl) ||
            SecretRedactor.Redact(argument) != argument)
            throw new ArgumentException("Use one line of template fields without credentials or control characters.");
        var words = Split(argument).ToArray();
        string query = words.Length == 0 ? "" : words[0].Trim();
        if (words.Length > 0 && (query.Length is 0 or > 128 || query.Contains('=')))
            throw new ArgumentException("Choose a template first. Use /blueprint to list the available names.");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in words.Skip(1))
        {
            int separator = word.IndexOf('=');
            if (separator <= 0 || !word.Take(separator).All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new ArgumentException("Use key=value for each field. Quote values that contain spaces.");
            string name = word[..separator].ToLowerInvariant();
            string value = word[(separator + 1)..].Trim();
            if (name.Length > 64 || value.Length is 0 or > 2048 || fields.Count >= 32 || !fields.TryAdd(name, value))
                throw new ArgumentException("Supply each field once, with a value between 1 and 2,048 characters.");
        }

        var choices = Match(query);
        if (choices.Count == 1 && fields.Keys.Except(choices[0].Slots.Select(slot => slot.Name)).Any())
            throw new ArgumentException("Unknown field. Choose from " + string.Join(", ", choices[0].Slots.Select(slot => slot.Name)) + ".");
        return new(query, choices, new ReadOnlyDictionary<string, string>(fields));
    }

    private static IReadOnlyList<AutomationBlueprint> Match(string query)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (query.Length == 0) return BlueprintCatalog.All;
        var all = BlueprintCatalog.All;
        var exact = all.FirstOrDefault(b => b.Key.Equals(query, comparison));
        if (exact != null) return [exact];
        var prefix = all.Where(b => b.Key.StartsWith(query, comparison) ||
            b.Title.Split(' ').Any(word => word.StartsWith(query, comparison))).ToArray();
        if (prefix.Length != 0) return prefix;
        var contains = all.Where(b => b.Key.Contains(query, comparison) || b.Title.Contains(query, comparison) ||
            b.Description.Contains(query, comparison)).ToArray();
        if (contains.Length != 0) return contains;

        // A close spelling only opens the template for review. It can never grant approval.
        var lower = query.ToLowerInvariant();
        return all.Select(b => (Template: b, Distance: Distance(lower, b.Key)))
            .Where(item => item.Distance <= Math.Max(1, item.Template.Key.Length / 4))
            .OrderBy(item => item.Distance).Take(3).Select(item => item.Template).ToArray();
    }

    private static int Distance(string query, string key)
    {
        int[] row = Enumerable.Range(0, key.Length + 1).ToArray();
        for (int i = 1; i <= query.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j <= key.Length; j++)
            {
                int previous = row[j];
                row[j] = Math.Min(1 + Math.Min(previous, row[j - 1]),
                    diagonal + (query[i - 1] == key[j - 1] ? 0 : 1));
                diagonal = previous;
            }
        }
        return row[^1];
    }

    private static IEnumerable<string> Split(string value)
    {
        int i = 0;
        while (i < value.Length)
        {
            if (char.IsWhiteSpace(value[i])) { i++; continue; }
            var part = new StringBuilder();
            char quote = '\0';
            while (i < value.Length)
            {
                char next = value[i++];
                if (quote == '\0' && char.IsWhiteSpace(next)) break;
                if (quote == '\0' && next is '\'' or '"') { quote = next; continue; }
                if (next == quote) { quote = '\0'; continue; }
                if (next == '\\' && quote != '\'' && i < value.Length &&
                    (value[i] is '"' or '\\' || quote == '\0' && value[i] is ' ' or '\''))
                    next = value[i++];
                part.Append(next);
            }
            if (quote != '\0') throw new ArgumentException("Close the quoted template field before continuing.");
            yield return part.ToString();
        }
    }
}
