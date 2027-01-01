using System.Globalization;
using System.Text;

namespace Hermes.Application;

/// <summary>A private transcript export. Parse only the text after /save, never a model response.</summary>
public sealed record SaveCommand(string Format, string? Filename = null, bool Redact = false)
{
    public const string Usage = """
        /save <json|md|html> ["filename"] [redact]
        Save committed conversation text to a new file. The default is sessions/saved under this profile.
        Match the filename extension to the format and quote spaces. Use redact to scan for additional credentials.
        Use snapshot for json or markdown for md. The JSON contains a text transcript.
        """;

    public static SaveCommand? Parse(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return null;
        if (arguments.Length > 8192 || WorkspaceReferences.HasHiddenControls(arguments) ||
            arguments.Contains('\r') || arguments.Contains('\n'))
            throw new ArgumentException("Use one line of up to 8,192 characters for /save.");

        string input = arguments.Trim();
        int end = input.IndexOfAny([' ', '\t']);
        string format = Canonical(end < 0 ? input : input[..end]);
        if (end < 0) return new(format);
        string tail = input[end..].Trim();
        if (Flag(tail)) return new(format, Redact: true);

        string name;
        string option;
        if (tail[0] is '"' or '\'')
        {
            int close = tail.IndexOf(tail[0], 1);
            if (close < 0 || close + 1 < tail.Length && !char.IsWhiteSpace(tail[close + 1]))
                throw new ArgumentException("Close the quoted filename before adding any option.");
            name = tail[1..close];
            option = tail[(close + 1)..].Trim();
        }
        else
        {
            int space = tail.IndexOfAny([' ', '\t']);
            name = space < 0 ? tail : tail[..space];
            option = space < 0 ? "" : tail[space..].Trim();
        }
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('-') || option.Length != 0 && !Flag(option))
            throw new ArgumentException(Usage);
        ValidateName(name, format);
        return new(format, name, option.Length != 0);

        static bool Flag(string text) => text.ToLowerInvariant() is "redact" or "--redact";
    }

    internal static string Canonical(string? format) => format?.ToLowerInvariant() switch
    {
        "md" or "markdown" => "md",
        "json" or "snapshot" => "json",
        "html" => "html",
        _ => throw new ArgumentException(Usage)
    };

    internal static bool UnsafePath(string path)
    {
        foreach (var rune in path.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return true;
        return false;
    }

    internal static void ValidateName(string name, string format)
    {
        if (UnsafePath(name)) throw new ArgumentException("Choose a filename without hidden characters.");
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension != "." + format && !(format == "md" && extension == ".markdown") &&
            !(format == "html" && extension == ".htm"))
            throw new ArgumentException($"Choose a filename ending in .{format} for this export.");
    }
}

/// <summary>Exact text and path of a proposed UTF-8 file. Do not send this private preview to a model.</summary>
public sealed class SavePreview
{
    internal SavePreview(string path, string format, string content, string omissions, bool redacted,
        int byteCount, int messageCount, int attachmentCount, int toolCount)
    {
        Path = path;
        Format = format;
        Content = content;
        Omissions = omissions;
        Redacted = redacted;
        ByteCount = byteCount;
        MessageCount = messageCount;
        AttachmentCount = attachmentCount;
        ToolCount = toolCount;
    }

    public string Path { get; }
    public string Format { get; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Content { get; }
    public string Omissions { get; }
    public bool Redacted { get; }
    public int ByteCount { get; }
    public int MessageCount { get; }
    public int AttachmentCount { get; }
    public int ToolCount { get; }
}
