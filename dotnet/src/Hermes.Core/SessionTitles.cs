using System.Buffers;
using System.Globalization;
using System.Text;

namespace Hermes.Core;

/// <summary>Validation shared by private and connected chat commands.</summary>
public static class SessionTitles
{
    public static string Validate(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var title = new StringBuilder(100);
        bool space = false;
        bool presentationBase = false;
        int count = 0;
        var rest = value.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out int used) != OperationStatus.Done ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                Rune.IsControl(rune) && rune.Value is not ('\n' or '\r' or '\t') ||
                (count == 0 || space) && Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ||
                rune.Value is 0xfe0e or 0xfe0f && !presentationBase ||
                rune.Value is 0x034f or 0x115f or 0x1160 or 0x17b4 or 0x17b5 or 0x2800 or 0x3164 or 0xffa0 or 0xfffc
                    or >= 0xfe00 and <= 0xfe0d or >= 0xe0100 and <= 0xe01ef)
                throw new ArgumentException("Use a readable title without hidden controls.", nameof(value));
            rest = rest[used..];
            presentationBase = Rune.IsSymbol(rune) || rune.Value is '#' or '*' or >= '0' and <= '9';
            if (Rune.IsWhiteSpace(rune))
            {
                space = count > 0;
                continue;
            }
            if (space)
            {
                title.Append(' ');
                count++;
                space = false;
            }
            if (++count > 100)
                throw new ArgumentException("Conversation titles are limited to 100 characters.", nameof(value));
            title.Append(rune.ToString());
        }
        if (count == 0) throw new ArgumentException("Enter a conversation title.", nameof(value));
        return title.ToString().Normalize();
    }

    /// <summary>Only a leading --here is a flag. A missing title requests a generated branch name.</summary>
    public static string? BranchTitle(string? argument)
    {
        var title = argument?.Trim(' ', '\t', '\n', '\r') ?? "";
        if (title.StartsWith("--here", StringComparison.OrdinalIgnoreCase) &&
            (title.Length == 6 || char.IsWhiteSpace(title[6])))
            title = title[6..].TrimStart(' ', '\t', '\n', '\r');
        return title.Length == 0 ? null : Validate(title);
    }
}
