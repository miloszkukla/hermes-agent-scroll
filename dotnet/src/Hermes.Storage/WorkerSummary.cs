using System.Text;
using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.Storage;

internal static partial class WorkerSummary
{
    // Only the final answer is eligible. The caller includes the task, context and known
    // credentials in the same denylist. Never persist a raw prefix if a full scan is impossible.
    internal static string? Clean(string? content, IEnumerable<string>? knownSecrets, bool privateFinding = false)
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

        string plain = Plain(content);
        string redacted = SecretRedactor.Redact(plain, sensitive);
        // Never turn a token that included hidden controls into a valid source reference.
        bool references = privateFinding && plain == content.ReplaceLineEndings("\n");
        redacted = Word().Replace(redacted, match =>
        {
            if (match.ValueSpan.IndexOfAny('/', '\\') < 0 && (!privateFinding || !EncodedPath().IsMatch(match.ValueSpan)))
                return match.Value;
            return references && SafeReference(match.Value) ? match.Value : "[path]";
        });
        redacted = redacted.Trim();
        if (redacted.Length == 0) return null;
        int offset = 0, remaining = privateFinding ? 32 * 1024 : 8000;
        foreach (var rune in redacted.EnumerateRunes())
        {
            remaining -= privateFinding ? rune.Utf8SequenceLength : 1;
            if (remaining < 0) break;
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

    // Display-only references. No path is resolved, opened or made into a link.
    private static bool SafeReference(string word) =>
        word.Length <= 256 && !word.Contains("..") && !word.Contains("./") &&
        SourceReference().IsMatch(word) && !SensitiveName().IsMatch(word);

    [GeneratedRegex(@"^(?:src|lib|test|tests|app|apps|include|pkg|internal|modules|packages)/" +
        @"(?:[A-Za-z][A-Za-z0-9._-]{0,62}/){0,6}[A-Za-z][A-Za-z0-9._-]{0,95}\." +
        @"(?:cs|axaml|xaml|fs|vb|js|ts|jsx|tsx|py|rb|rs|go|java|swift|cpp|hpp|c|h|kt|sql|css|html|vue)" +
        @":[1-9][0-9]{0,6}(?::[1-9][0-9]{0,6})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourceReference();

    [GeneratedRegex(@"key|pass|secret|auth|token|credential|private|cert|ssh|wallet|profile|cookie|vault",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveName();

    [GeneratedRegex(@"[\u2044\u2215\u2216\u29f5\u29f8\ufe68\uff0f\uff3c]|%[a-f0-9]{2}|%u[0-9a-f]{4}|&(?:#|sol;|bsol;)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EncodedPath();
}
