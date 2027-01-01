using System.Text;
using System.Text.RegularExpressions;
using Hermes.Core;

namespace Hermes.Context;

internal static class CompactionRecovery
{
    private const string Guides = "\n\n## Pruned Skills\nGuide text was omitted. Check current instructions before relying on a guide.";
    private const string Requests = "\n\n## User requests (selected excerpts, newest first)\nLater changes take precedence over quoted history.";
    private static readonly Regex GuideName = new(
        @"\A(?:[a-z0-9][a-z0-9_-]{0,63}/)?[a-z0-9][a-z0-9_-]{0,63}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly string[] Scaffolding =
    [
        "[System:", "[CONTEXT", "[PRIOR CONTEXT", "[IMPORTANT: Background", "[Your active task list",
        "[Planning state preserved", "[ASYNC DELEGATION", "[OUT-OF-BAND", "Cronjob Response:", "[Selected skill "
    ];

    internal static string WithoutGuideList(string text)
    {
        int start = text.LastIndexOf(Guides + "\n", StringComparison.Ordinal);
        if (start < 0) return text;
        foreach (var line in text.AsSpan(start + Guides.Length + 1).EnumerateLines())
            if (!line.StartsWith("- ") || !GuideName.IsMatch(line[2..])) return text;
        return text[..start];
    }

    // Recovery markers describe historical reads only. A model must request a new view to get current content.
    internal static string Skills(IReadOnlyList<ChatMessage> rows, int budget, IReadOnlyList<string> secrets,
        CancellationToken token)
    {
        int left = budget - TokenCounter.Text(Guides);
        if (left < 4) return "";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new StringBuilder();
        for (var index = rows.Count - 1; index >= 0 && left > 0 && seen.Count < 8; index--)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[index];
            if (CompactionSummary.IsSummary(row))
            {
                var start = row.Content.LastIndexOf(Guides + "\n", StringComparison.Ordinal);
                if (start < 0) continue;
                foreach (var line in row.Content.AsSpan(start + Guides.Length + 1).EnumerateLines())
                {
                    if (!line.StartsWith("- ") || line.Length > 131 || seen.Count == 8) break;
                    Add(line[2..].ToString());
                }
            }
            else if (row is { Role: "assistant", ToolCalls: { Count: <= 64 } calls })
            {
                foreach (var call in calls)
                {
                    if (SkillViewEvidence.Read(rows, index, call) is not { Content.Length: > 0 } view ||
                        !GuideName.IsMatch(view.Requested) ||
                        view.Requested[(view.Requested.LastIndexOf('/') + 1)..] != view.Name)
                        continue;
                    Add(view.Requested);
                    if (seen.Count == 8) break;
                }
            }
        }
        return result.Length == 0 ? "" : Guides + result;

        void Add(string name)
        {
            if (!GuideName.IsMatch(name) || SecretRedactor.Redact(name, secrets) != name || seen.Contains(name)) return;
            var line = "\n- " + name;
            int cost = TokenCounter.Text(line);
            if (cost > left) return;
            seen.Add(name);
            result.Append(line);
            left -= cost;
        }
    }

    internal static string UserExcerpts(IReadOnlyList<ChatMessage> rows, int budget, IReadOnlyList<string> secrets)
    {
        int left = budget - TokenCounter.Text(Requests);
        if (left < 24) return "";
        var selected = rows.Where(row => row.Role == "user" && !row.IsError && Genuine(row.Content)).ToArray();
        if (selected.Length == 0) return "";
        // Keep the brief as well as the most recent correction when there is space for both.
        var quotes = new StringBuilder();
        foreach (var row in selected.Skip(1).Reverse().Take(2).Append(selected[0]))
        {
            if (left < 12) break;
            bool opening = ReferenceEquals(row, selected[0]);
            int share = Math.Min(200, opening ? left : left * 2 / 3);
            var text = SecretRedactor.Redact(AttachedContext.Original(row.Content), secrets).ReplaceLineEndings(" ").Trim();
            var line = "\n> " + CompactionSummary.Limit(text, share - 2).ReplaceLineEndings(" ");
            int cost = TokenCounter.Text(line);
            if (cost > left) continue;
            quotes.Append(line);
            left -= cost;
        }
        return quotes.Length == 0 ? "" : Requests + quotes;
    }

    internal static bool Genuine(string content)
    {
        var text = AttachedContext.Original(content).TrimStart();
        if (text.Length == 0 || StandingGoalPrompt.IsAutomatic(text) ||
            Scaffolding.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal))) return false;
        // Inline skill activations contain a private guide and cannot be quoted as the user's own words.
        return !text.StartsWith("---\n", StringComparison.Ordinal) && !text.StartsWith("---\r", StringComparison.Ordinal) &&
            !(text.StartsWith("Use the ", StringComparison.Ordinal) && text.Contains(" skill.\n\n---", StringComparison.Ordinal));
    }
}
