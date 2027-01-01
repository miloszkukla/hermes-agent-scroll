using System.Text.Json;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

public sealed partial class ToolBridge
{
    private readonly Lock _ledger = new();
    private readonly HashSet<string> _shown = new(StringComparer.Ordinal);
    private int _misses;

    private static readonly HashSet<string> StopWords = new(
        "a an the my our your this that these those to of for in on at with from by and or me i it is are be please can how what which into about some via using use need want do does mcp tool tools"
            .Split(' '), StringComparer.Ordinal);

    private static readonly Dictionary<string, string> Actions = new[]
    {
        "list show enumerate browse", "get fetch read retrieve view open info details", "find search query lookup",
        "create add new make insert generate compose", "update edit modify change patch rename", "delete remove trash",
        "send post deliver", "run execute exec invoke", "download pull export save", "upload push import attach",
        "publish host deploy share"
    }.SelectMany(group => group.Split(' ').Select(word => (Key: Stem(word), Group: group.Split(' ')[0])))
        .ToDictionary(item => item.Key, item => item.Group, StringComparer.Ordinal);

    private static string Stem(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) &&
            !word.EndsWith("us", StringComparison.Ordinal)) word = word[..^1];
        if (word.Length > 5 && word.EndsWith("ing", StringComparison.Ordinal))
        {
            word = word[..^3];
            if (word[^1] == word[^2]) word = word[..^1];
        }
        else if (word.Length > 4 && word.EndsWith("ed", StringComparison.Ordinal)) word = word[..^2];
        return word.Length > 3 && word.EndsWith('e') ? word[..^1] : word;
    }

    private static IEnumerable<string> Tokens(string text)
    {
        int start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            bool split = i == text.Length || !char.IsLetterOrDigit(text[i]);
            bool camel = !split && i > start && char.IsUpper(text[i]) &&
                (char.IsLower(text[i - 1]) || i + 1 < text.Length && char.IsLower(text[i + 1]));
            if (!split && !camel) continue;
            if (i > start)
            {
                var word = text[start..i].ToLowerInvariant();
                if (word.Length <= 128 && !StopWords.Contains(word))
                {
                    var stem = Stem(word);
                    yield return Actions.GetValueOrDefault(stem, stem);
                }
            }
            start = split ? i + 1 : i;
        }
    }

    private sealed class Entry
    {
        internal readonly string Name;
        internal readonly string Description;
        internal readonly string Listing = "";
        internal readonly string Source;
        internal readonly string SourceName;
        internal readonly string? Server;
        internal readonly DeferredToolSchema? Schema;
        internal readonly string[] Required = [];
        internal readonly Dictionary<string, int> Fields = new(StringComparer.Ordinal);

        internal Entry(ToolDefinition tool)
        {
            Name = tool.Name;
            var parts = Name.Split("__", 3, StringSplitOptions.None);
            Server = parts is ["mcp", { Length: > 0 }, _] ? parts[1] : null;
            Source = Server == null ? "plugin" : "mcp";
            SourceName = Server == null ? Name.Split('_', 2)[0] : "mcp-" + Server;
            Description = "";
            if (tool.Description.Length > 8192 || SystemPromptBuilder.ContainsSuspiciousInstructions(tool.Description)) return;
            Description = SecretRedactor.Redact(Terminal.CleanOutput(tool.Description));
            Schema = DeferredToolSchema.Load(tool.ParametersJson);
            if (Schema == null) return;
            var prefix = $"External MCP tool on {Server}. Requires permission. ";
            var purpose = Server != null && Description.StartsWith(prefix, StringComparison.Ordinal)
                ? Description[prefix.Length..] : Description;
            Listing = Clip(string.Join(' ', purpose.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 80);
            if (Schema.Root.TryGetProperty("required", out var required))
                Required = required.EnumerateArray().Take(32).Select(item => Clip(item.GetString()!, 64)).ToArray();
            foreach (var term in Tokens(purpose)) Fields[term] = 1;
            if (Schema.Root.TryGetProperty("properties", out var properties))
                foreach (var field in properties.EnumerateObject())
                    foreach (var term in Tokens(field.Name)) Fields[term] = 2;
            if (Server != null)
                foreach (var term in Tokens(Server)) Fields[term] = 2;
            foreach (var term in Tokens(parts[^1])) Fields[term] = 3;
        }

        internal object Summary() => new { Source, SourceName, description = Clip(Description, 500), Required };
    }

    private sealed record Match(Entry Entry, double Coverage, double Score, bool Strong);

    private static IEnumerable<Entry> Rank(Entry[] catalog, string query, int limit, out bool partial, out bool anchored)
    {
        var terms = Tokens(query).Distinct(StringComparer.Ordinal).ToArray();
        var services = catalog.Select(entry => entry.Server).OfType<string>().Distinct()
            .Where(name => Tokens(name).Any() && Tokens(name).All(terms.Contains)).ToHashSet(StringComparer.Ordinal);
        anchored = services.Count > 0;
        var pool = services.Count == 0 ? catalog : catalog.Where(entry => services.Contains(entry.Server!)).ToArray();
        var weighted = terms.Select(term =>
        {
            var count = pool.Count(entry => entry.Fields.ContainsKey(term));
            return (Term: term, Weight: Math.Max(0.25, Math.Log((pool.Length + 1.0) / (count + 0.5))), Known: count > 0);
        }).ToArray();
        var total = weighted.Sum(term => term.Weight);
        var candidates = new List<Match>();
        bool hasObject = terms.Any(term => !Actions.ContainsValue(term));
        foreach (var entry in pool)
        {
            if (total == 0) break;
            double matched = 0, score = 0;
            bool content = false, missingAction = false;
            foreach (var term in weighted)
            {
                bool action = Actions.ContainsValue(term.Term);
                if (!entry.Fields.TryGetValue(term.Term, out var weight))
                {
                    missingAction |= action;
                    continue;
                }
                matched += term.Weight;
                score += term.Weight * weight;
                content |= !action;
            }
            var coverage = matched / total;
            if (coverage < 0.34 || hasObject && !content) continue;
            bool strong = coverage >= 0.60 && !missingAction && weighted.All(term => term.Known)
                && (entry.Server == null || services.Count > 0 || matched == total);
            candidates.Add(new(entry, coverage, score, strong));
        }
        var sorted = candidates.OrderByDescending(hit => hit.Strong).ThenByDescending(hit => hit.Coverage)
            .ThenByDescending(hit => hit.Score).ThenBy(hit => hit.Entry.Name.Length)
            .ThenBy(hit => hit.Entry.Name, StringComparer.Ordinal).ToArray();
        partial = sorted.Length > 0 && !sorted[0].Strong;
        return sorted.Where(hit => hit.Strong).Concat(sorted.Where(hit => !hit.Strong).Take(3))
            .Take(limit).Select(hit => hit.Entry);
    }

    private string[] LoadedMatches(string query)
    {
        var terms = Tokens(query).ToHashSet(StringComparer.Ordinal);
        return _direct.Select(name => (Name: name, Terms: Tokens(name).ToArray()))
            .Where(item => item.Terms.Length > 0 && item.Terms.All(terms.Contains))
            .OrderByDescending(item => item.Terms.Length).ThenBy(item => item.Name, StringComparer.Ordinal)
            .Take(2).Select(item => item.Name).ToArray();
    }

    private ToolResult Search(string[] queries, int limit, CancellationToken token)
    {
        var catalog = _deferred.Values.Where(entry => entry.Schema != null).ToArray();
        var sources = catalog.GroupBy(entry => entry.Server ?? entry.SourceName).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Take(32).Select(g => new { name = g.Key, tool_count = g.Count() }).ToArray();
        var tools = new Dictionary<string, object>(StringComparer.Ordinal);
        var results = new List<object>();
        lock (_ledger)
        {
            var refused = _misses >= 6;
            foreach (var query in queries)
            {
                token.ThrowIfCancellationRequested();
                if (refused)
                {
                    results.Add(new { query, outcome = "none", matches = Array.Empty<string>(), refused,
                        notice = "Search stopped for this turn. Use a different approach." });
                    continue;
                }
                var exact = catalog.FirstOrDefault(e => e.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
                if (exact == null)
                {
                    var bySuffix = catalog.Where(e => e.Name.EndsWith("__" + query, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (bySuffix.Length == 1) exact = bySuffix[0];
                }
                var normalized = string.Join('_', query.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                var direct = exact == null ? _direct.FirstOrDefault(name =>
                    name.Equals(normalized, StringComparison.OrdinalIgnoreCase)) : null;
                bool partial = false, anchored = false;
                Entry[] hits = exact != null ? [exact] : direct != null ? [] : Rank(catalog, query, limit, out partial, out anchored).ToArray();
                string[] loaded = direct != null ? [direct] :
                    !anchored && (partial || hits.Length == 0) ? LoadedMatches(query) : [];
                if (loaded.Length != 0) hits = [];
                var matches = hits.Select(entry => entry.Name).ToArray();
                foreach (var entry in hits) tools.TryAdd(entry.Name, entry.Summary());
                var outcome = loaded.Length != 0 ? "loaded" : hits.Length == 0 ? "none" : partial ? "partial" : "found";
                var hint = outcome switch
                {
                    "none" => "No match. Use a different approach.",
                    "loaded" => "Already loaded. Call the tool directly.",
                    "partial" => "Closest matches only. Inspect the schemas before use.",
                    _ => null
                };
                var newNames = (loaded.Length != 0 ? loaded : matches).Count(_shown.Add) > 0;
                _misses = newNames ? 0 : _misses + 1;
                results.Add(new
                {
                    query, outcome, matches, hint, loaded = loaded.Length == 0 ? null : loaded,
                    available_sources = outcome == "none" ? sources : null,
                    notice = _misses >= 3 ? "No new tools. Stop rephrasing and use a different approach." : null
                });
            }
        }
        return Reply(new { queries, total_available = catalog.Length, results, tools });
    }
}
