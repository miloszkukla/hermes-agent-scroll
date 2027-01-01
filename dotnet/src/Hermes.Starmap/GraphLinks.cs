using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Tools;

namespace Hermes.Starmap;

public static partial class LearningGraph
{
    private static void ReadCards(FileAccessPolicy profile, List<StarmapMemoryCard> cards, string[] known,
        ref bool truncated, CancellationToken token)
    {
        var store = new MemoryStore(profile.Root);
        foreach (var (target, source, filename) in new[] { ("memory", "memory", "MEMORY.md"), ("user", "profile", "USER.md") })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var path = profile.Resolve(Path.Join("memories", filename));
                if (!File.Exists(path)) continue;
                var timestamp = Modified(path);
                var entries = store.Read(target);
                truncated |= entries.Count > MaxMemoryCards / 2;
                foreach (var entry in entries.Take(MaxMemoryCards / 2))
                {
                    token.ThrowIfCancellationRequested();
                    var text = DisplayText(entry, known);
                    if (text.Length == 0) continue;
                    var first = text.Split('\n', 2)[0].TrimStart('#', ' ').Trim();
                    var title = Clip(first, 80);
                    if (title.Length < first.Length) title += "…";
                    if (title.Length == 0) title = source == "memory" ? "Memory" : "Profile";
                    var body = Clip(text, 1200);
                    truncated |= body.Length < text.Length;
                    // Hash the full redacted card, never a secret that was withheld from the display.
                    var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
                    var id = FormattableString.Invariant($"memory:{source}:{cards.Count}:{fingerprint}");
                    cards.Add(new(id, source, timestamp, title, body, fingerprint));
                }
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                truncated = true;
            }
        }
    }

    private static string DisplayText(string text, string[] known)
    {
        var output = new StringBuilder();
        foreach (var rune in SecretRedactor.Redact(text, known).EnumerateRunes())
            if (rune.Value is '\n' or '\t' || Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format))
                output.Append(rune.ToString());
        return SecretRedactor.Redact(output.ToString(), known).Trim();
    }

    private static string Clip(string text, int length)
    {
        if (text.Length <= length) return text;
        var end = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (length-- == 0) break;
            end += rune.Utf16SequenceLength;
        }
        return text[..end];
    }

    private static List<StarmapEdge> RelatedEdges(Skill[] skills, int limit, ref bool truncated, CancellationToken token)
    {
        var names = skills.Select(s => s.Node.Id).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<StarmapEdge>();
        var edges = new List<StarmapEdge>();
        foreach (var skill in skills)
        {
            token.ThrowIfCancellationRequested();
            var name = skill.Node.Id;
            foreach (var target in skill.Related)
            {
                if (name == target || !names.Contains(target)) continue;
                var edge = string.CompareOrdinal(name, target) < 0
                    ? new StarmapEdge(name, target) : new StarmapEdge(target, name);
                if (!seen.Add(edge)) continue;
                if (edges.Count >= limit)
                {
                    truncated = true;
                    return edges;
                }
                edges.Add(edge);
            }
        }
        return edges;
    }

    [GeneratedRegex(@"[a-z0-9]{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    private static HashSet<string> Tokens(string text) => Words().Matches(text.ToLowerInvariant())
        .Select(match => match.Value).ToHashSet(StringComparer.Ordinal);

    private static List<StarmapEdge> MemoryEdges(Skill[] skills, List<StarmapMemoryCard> cards, CancellationToken token)
    {
        var edges = new List<StarmapEdge>();
        if (cards.Count == 0 || skills.Length == 0) return edges;
        var keys = skills.Select(s => (Name: s.Node.Id, Tokens: Tokens(s.Node.Id))).ToArray();
        foreach (var card in cards)
        {
            token.ThrowIfCancellationRequested();
            var text = card.Title + "\n" + card.Body;
            var tokens = Tokens(text);
            var results = keys.Select(skill => (skill.Name, Score: skill.Tokens.Count(tokens.Contains) +
                    (text.Contains(skill.Name, StringComparison.OrdinalIgnoreCase) ? 6 : 0)))
                .Where(skill => skill.Score > 0).OrderByDescending(skill => skill.Score)
                .ThenBy(skill => skill.Name, StringComparer.Ordinal).Take(4);
            foreach (var match in results)
                edges.Add(new(card.Id, match.Name));
        }
        return edges;
    }
}
