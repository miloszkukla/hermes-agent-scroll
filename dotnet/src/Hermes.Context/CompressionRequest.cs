using System.Globalization;

namespace Hermes.Context;

/// <summary>Arguments following /compact or /compress. A malformed option never becomes a focus topic.</summary>
public sealed record CompressionRequest(bool Preview, int? KeepLast, string? Focus)
{
    internal const int MaximumExchanges = 100;

    public static CompressionRequest Parse(string? arguments)
    {
        var preview = false;
        var words = new List<string>();
        foreach (var word in (arguments ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            // Smart punctuation on mobile keyboards can combine two hyphens into a single dash.
            var option = word[0] switch
            {
                '–' or '—' => "--" + word[1..],
                '−' or '‑' or '‐' => "-" + word[1..],
                _ => word
            };
            switch (option.ToLowerInvariant())
            {
                case "--preview" or "--dry-run" or "--dryrun":
                    preview = true;
                    break;
                case "--aggressive":
                    throw new ArgumentException("Hard truncation is unsupported. Use /compress here [N] instead.");
                default:
                    words.Add(option);
                    break;
            }
        }

        if (words.Count == 0) return new(preview, null, null);
        if (words.Count >= 3 && words[0].Equals("up", StringComparison.OrdinalIgnoreCase) &&
            words[1].Equals("to", StringComparison.OrdinalIgnoreCase) &&
            words[2].Equals("here", StringComparison.OrdinalIgnoreCase))
            words.RemoveRange(0, 2);

        var first = words[0].ToLowerInvariant();
        if (first == "here" && words.Count == 1) return new(preview, 2, null);
        if (first is "here" or "--keep" or "-k" || first.StartsWith("--keep=", StringComparison.Ordinal))
        {
            var count = first.StartsWith("--keep=", StringComparison.Ordinal)
                ? words.Count == 1 ? first[7..] : null
                : words.Count == 2 ? words[1] : null;
            if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var keep) ||
                keep is < 1 or > MaximumExchanges)
                throw new ArgumentException($"Choose 1 to {MaximumExchanges} exchanges with /compress here N or --keep N.");
            return new(preview, keep, null);
        }
        if (words.Any(word => word.StartsWith('-')))
            throw new ArgumentException("Unknown compression option. Use /compress [--preview] [here N | --keep N | focus].");
        return new(preview, null, string.Join(' ', words));
    }
}
