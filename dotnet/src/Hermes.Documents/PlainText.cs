using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.Documents;

internal static partial class PlainText
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F\u200B-\u200F\u202A-\u202E\u2066-\u2069\uFEFF]")]
    internal static partial Regex HiddenCharacters();

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiSequences();

    internal static string CleanOutput(string text) => HiddenCharacters().Replace(AnsiSequences().Replace(text, ""), "");

    internal static string Decode(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(Encoding.UTF8.Preamble))
            data = data[Encoding.UTF8.Preamble.Length..];
        if (data.Contains((byte)0))
            throw new InvalidDataException("This is not a UTF-8 text file.");
        try
        {
            return StrictUtf8.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("This is not a UTF-8 text file.");
        }
    }
}
