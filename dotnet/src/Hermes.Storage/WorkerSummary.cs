using System.Text;
using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.Storage;

internal static partial class WorkerSummary
{
    // Only the final answer is eligible. The caller includes the task, context and known
    // credentials in the same denylist. Never persist a raw prefix if a full scan is impossible.
    internal static string? Clean(string? content, IEnumerable<string>? knownSecrets)
    {
        if (string.IsNullOrEmpty(content) || content.Length > 256 * 1024) return null;
        var sensitive = new HashSet<string>(StringComparer.Ordinal);
        int budget = 1024 * 1024, count = 0;
        foreach (var item in knownSecrets ?? [])
        {
            if (++count > 256) return null;
            if (string.IsNullOrEmpty(item)) continue;
            if (item.Length > budget) return null;
            budget -= item.Length;
            sensitive.Add(item);
            sensitive.Add(Plain(item));
        }

        string redacted = SecretRedactor.Redact(Plain(content), sensitive);
        // Keep findings, not workspace paths or unreviewed URLs embedded in them.
        redacted = Word().Replace(redacted, match => match.ValueSpan.IndexOfAny('/', '\\') >= 0 ? "[path]" : match.Value);
        redacted = redacted.Trim();
        if (redacted.Length == 0) return null;
        int offset = 0, remaining = 8000;
        foreach (var rune in redacted.EnumerateRunes())
        {
            if (remaining-- == 0) break;
            offset += rune.Utf16SequenceLength;
        }
        return redacted[..offset];
    }

    private static string Plain(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (char c in text.ReplaceLineEndings("\n"))
        {
            if (char.IsControl(c) && c is not ('\n' or '\t') ||
                c is >= '\u200B' and <= '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2060' and <= '\u2069' or '\uFEFF')
                continue;
            result.Append(c);
        }
        return result.ToString();
    }

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
