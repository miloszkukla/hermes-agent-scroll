using System.Globalization;
using System.Text;
using Hermes.Context;

namespace Hermes.Cli;

// Worker previews and side answers share the same private terminal and credential boundary.
internal static class TerminalText
{
    private static bool Hidden(Rune rune) => Rune.IsControl(rune) ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } &&
        !id.EnumerateRunes().Any(rune => Rune.IsWhiteSpace(rune) || Hidden(rune) || rune == Rune.ReplacementChar);

    internal static bool ValidNote(string text) => text.Length <= 4000 && Encoding.UTF8.GetByteCount(text) <= 8192 &&
        !text.EnumerateRunes().Any(rune => rune == Rune.ReplacementChar || Hidden(rune) && rune.Value is not ('\n' or '\t'));

    internal static string Visible(string? value, string[] secrets, int limit = 140, bool multiline = false)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Length > 131_072) return "[oversized text omitted]";
        string text = SecretRedactor.Redact(value.Replace("\r\n", "\n"), secrets);
        var visible = new StringBuilder(Math.Min(text.Length, limit));
        foreach (var rune in text.EnumerateRunes())
        {
            if (visible.Length + rune.Utf16SequenceLength > limit)
            {
                if (visible.Length == limit)
                    visible.Length -= char.IsLowSurrogate(visible[^1]) ? 2 : 1;
                return visible.Append('…').ToString().Trim();
            }
            if (Hidden(rune) && !(multiline && rune.Value == '\n')) visible.Append(' ');
            else visible.Append(rune);
        }
        return visible.ToString().Trim();
    }
}

public sealed partial class CliApplication
{
    private string[] TerminalSecrets()
    {
        var secrets = ResearchSecrets().ToList();
        if (_args.Has("remote"))
        {
            secrets.AddRange(RemoteHeaders().Values);
            secrets.Add(RemoteCredential().Token);
        }
        return secrets.ToArray();
    }
}
