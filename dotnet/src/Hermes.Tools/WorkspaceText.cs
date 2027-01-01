using System.Text;
using Hermes.Context;

namespace Hermes.Tools;

/// <summary>Marked UTF-16 and UTF-8 files retain their byte order mark across edits.</summary>
internal sealed record WorkspaceText(string Content, Encoding Encoding, UnixFileMode? Mode)
{
    internal static WorkspaceText New(string text) => new(text, new UTF8Encoding(false, true), null);

    internal static WorkspaceText Load(string path, ReadOnlySpan<byte> data) =>
        Decode(data, OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(path));

    internal static WorkspaceText Decode(ReadOnlySpan<byte> data, UnixFileMode? mode)
    {
        Encoding encoding = data.StartsWith(Encoding.Unicode.Preamble) ? new UnicodeEncoding(false, true, true) :
            data.StartsWith(Encoding.BigEndianUnicode.Preamble) ? new UnicodeEncoding(true, true, true) :
            new UTF8Encoding(data.StartsWith(Encoding.UTF8.Preamble), true);
        try
        {
            var text = encoding.GetString(data[encoding.Preamble.Length..]);
            if (text.Contains('\0'))
                throw new InvalidDataException("This is not a text file.");
            return new(text, encoding, mode);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("Choose a UTF-8 or byte-order-marked UTF-16 text file.");
        }
    }

    internal byte[] Encode()
    {
        if (Content.Contains('\0'))
            throw new ArgumentException("Only text files can be edited.");
        var length = checked(Encoding.GetByteCount(Content) + Encoding.Preamble.Length);
        if (length > WorkspaceFiles.MaxFileBytes)
            throw new ArgumentException("The change exceeds the file size limit.");
        var output = new byte[length];
        Encoding.Preamble.CopyTo(output);
        Encoding.GetBytes(Content.AsSpan(), output.AsSpan(Encoding.Preamble.Length));
        return output;
    }

    internal string ReplaceWhole(string text)
    {
        var firstNewline = Content.IndexOf('\n');
        if (firstNewline > 0 && Content[firstNewline - 1] == '\r')
            return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        return text;
    }

    internal static string ForModel(string path, string content)
    {
        var code = Path.GetExtension(path).ToLowerInvariant() is
            ".cs" or ".fs" or ".vb" or ".py" or ".js" or ".jsx" or ".ts" or ".tsx" or ".go" or ".rs" or
            ".c" or ".cpp" or ".h" or ".hpp" or ".java" or ".kt" or ".swift" or ".php" or ".rb";
        return code ? SecretRedactor.RedactCode(content) : SecretRedactor.Redact(content);
    }

    internal static string ModelDiff(string relative, string? before, string? after)
    {
        // Redact the complete documents before taking a hunk so even a private key spanning hunk boundaries stays hidden.
        var left = before == null ? null : ForModel(relative, before);
        var right = after == null ? null : ForModel(relative, after);
        if (left == right && before != after)
            return "[Edited text redacted.]";
        try { return TextPatch.Diff(relative, left, right); }
        catch (InvalidOperationException) when (left != before || right != after)
        {
            // A scan can mask one complete side of a small edit. The operator still reviews the original, bounded diff.
            return "[Redacted diff too large to display.]";
        }
    }
}
