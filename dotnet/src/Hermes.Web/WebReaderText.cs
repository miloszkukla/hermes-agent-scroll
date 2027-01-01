using System.Globalization;
using System.Text;

namespace Hermes.Web;

public sealed partial class WebTools
{
    // Reject hidden characters in destinations instead of displaying a sanitized URL that differs from the request.
    private Uri? BrowserAddress(string input)
    {
        var address = WebAddress.Page(input, _config, _secrets);
        if (_reader == null || address == null)
            return address;
        if (ReaderLiteral(input) != input)
            return null;
        var text = address.AbsoluteUri;
        for (var pass = 0; pass <= 4; pass++)
        {
            if (ReaderLiteral(text) != text)
                return null;
            var decoded = Uri.UnescapeDataString(text);
            if (decoded == text)
                return address;
            text = decoded;
        }
        return null;
    }

    private string CleanReaderText(string text)
    {
        var clean = Clean(text);
        // Joining across invisible characters can reveal a split credential. Redact before taking a screen slice.
        var joined = ReaderLiteral(clean, remove: true);
        if (joined != clean)
        {
            var redacted = Clean(joined);
            if (redacted != joined)
                return redacted;
        }
        return clean;
    }

    // Escape before JSON serialization so consumers rendering decoded strings cannot reactivate format controls.
    private static string ReaderLiteral(string value, bool remove = false)
    {
        StringBuilder? result = null;
        var start = 0;
        var offset = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var length = rune.Utf16SequenceLength;
            if (rune.Value != ' ' && (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                rune.Value is 0x034f or 0x115f or 0x1160 or 0x17b4 or 0x17b5 or 0x2800 or 0x3164 or 0xffa0 or
                    >= 0x180b and <= 0x180f or >= 0xfe00 and <= 0xfe0f or >= 0xe0100 and <= 0xe01ef))
            {
                result ??= new StringBuilder(value.Length);
                result.Append(value, start, offset - start);
                if (!remove)
                    result.Append(length == 1 ? $"\\u{rune.Value:X4}" : $"\\U{rune.Value:X8}");
                start = offset + length;
            }
            offset += length;
        }
        return result?.Append(value, start, value.Length - start).ToString() ?? value;
    }
}
