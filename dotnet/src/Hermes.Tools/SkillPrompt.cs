using System.Text;
using Hermes.Context;

namespace Hermes.Tools;

internal static class SkillPrompt
{
    internal const int Limit = 6_000;
    private const string Separator = " — ";

    // Reserve room for guide names first. A long description must never hide a later guide.
    internal static string Build(IReadOnlyList<SkillInfo> skills)
    {
        if (skills.Count == 0) return "";
        var rows = new List<(SkillInfo Guide, string? Category)>();
        int available = Limit - SystemPromptBuilder.SkillIndexHeader.Length;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = skills.Where(s => Slug(s.Name))
            .Select(s => (Guide: s, Category: Slug(s.Category) ? s.Category : null))
            .OrderBy(row => row.Guide.IsBundled)
            .ThenBy(row => row.Category, StringComparer.Ordinal)
            .ThenBy(row => row.Guide.Name, StringComparer.Ordinal);
        foreach (var row in ordered)
        {
            var name = row.Guide.Name;
            if (!seen.Add(name) || SecretRedactor.Redact(name) != name) continue;
            if (available < name.Length + 3) break;
            rows.Add(row);
            available -= name.Length + 3;
        }
        if (rows.Count == 0) return "";

        string footer = "";
        while (rows.Count < skills.Count)
        {
            footer = FormattableString.Invariant($"\n{skills.Count - rows.Count} more guides. Use skills_list for the complete catalog.");
            if (footer.Length <= available) break;
            available += rows[^1].Guide.Name.Length + 3;
            rows.RemoveAt(rows.Count - 1);
        }
        available -= footer.Length;

        var groups = rows.GroupBy(row => (row.Guide.IsBundled, row.Category)).ToArray();
        var headings = groups.Select(group => group.Key.Category is { } category && group.Count() > 1 &&
            SecretRedactor.Redact(category) == category ? $"\n[{category}]" : "").ToArray();
        int headingCost = headings.Sum(header => header.Length);
        bool showHeadings = headingCost <= available / 3;
        if (showHeadings) available -= headingCost;

        var index = new StringBuilder(SystemPromptBuilder.SkillIndexHeader);
        int remaining = rows.Count;
        for (int group = 0; group < groups.Length; group++)
        {
            if (showHeadings) index.Append(headings[group]);
            foreach (var row in groups[group])
            {
                index.Append("\n- ").Append(row.Guide.Name);
                int share = Math.Min(192, Math.Max(32, available / remaining--));
                int room = Math.Min(available, share) - Separator.Length;
                if (room < 16 || row.Guide.Description is not { Length: > 0 and <= 1_024 } text ||
                    SystemPromptBuilder.ContainsSuspiciousInstructions(text)) continue;
                var description = SecretRedactor.Redact(text).ReplaceLineEndings(" ").Trim();
                if (description.Length == 0) continue;
                if (description.Length > room)
                {
                    int length = char.IsHighSurrogate(description[room - 2]) ? room - 2 : room - 1;
                    description = description[..length].TrimEnd() + "…";
                }
                index.Append(Separator).Append(description);
                available -= Separator.Length + description.Length;
            }
        }
        return index.Append(footer).ToString();
    }

    private static bool Slug(string? text) => text is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(text[0]) &&
        text.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789_-") < 0;
}
