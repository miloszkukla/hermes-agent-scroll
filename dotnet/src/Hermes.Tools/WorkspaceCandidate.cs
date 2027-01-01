using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Hermes.Tools;

/// <summary>Validate the complete proposed text without executing code or resolving YAML aliases.</summary>
internal static class WorkspaceCandidate
{
    private static readonly HashSet<string> Containers = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".docm", ".xls", ".xlsx", ".xlsm", ".xlsb", ".ppt", ".pps", ".pot",
        ".pptx", ".pptm", ".ppsx", ".ppsm", ".odt", ".ods", ".odp", ".rtf", ".epub"
    };

    private static readonly HashSet<string> Binary = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tiff", ".tif",
        ".mp4", ".mov", ".avi", ".mkv", ".webm", ".wmv", ".flv", ".m4v", ".mpeg", ".mpg",
        ".mp3", ".wav", ".ogg", ".flac", ".aac", ".m4a", ".wma", ".aiff", ".opus",
        ".zip", ".tar", ".gz", ".bz2", ".7z", ".rar", ".xz", ".z", ".tgz", ".iso",
        ".exe", ".dll", ".so", ".dylib", ".bin", ".o", ".a", ".obj", ".lib", ".app", ".msi", ".deb", ".rpm",
        ".ttf", ".otf", ".woff", ".woff2", ".eot", ".pyc", ".pyo", ".class", ".jar", ".war", ".ear",
        ".node", ".wasm", ".rlib", ".sqlite", ".sqlite3", ".db", ".mdb", ".idx", ".psd", ".ai", ".eps",
        ".sketch", ".fig", ".xd", ".blend", ".3ds", ".max", ".swf", ".fla", ".lockb", ".dat", ".data"
    };

    internal static void CheckTarget(string path, string? original)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (Containers.Contains(ext))
            throw new InvalidDataException("A plain-text edit cannot produce a document container. Save the text as a separate text file.");
        if (SqlitePreview.IsSidecar(path))
            throw new InvalidDataException("SQLite journal and shared memory files cannot be written with text tools.");
        if (original != null && (Binary.Contains(ext) || original.StartsWith("%PDF-", StringComparison.Ordinal)))
            throw new InvalidDataException("Text tools cannot overwrite an existing binary, database or PDF file.");
    }

    internal static void CheckSyntax(string path, string? original, string candidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".json")
            CheckJson(original, candidate, token);
        else if (ext is ".yaml" or ".yml")
            CheckYaml(candidate, token);
    }

    private static void ParseJson(string source, CancellationToken token)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(source), new JsonReaderOptions { MaxDepth = 256 });
        while (reader.Read()) token.ThrowIfCancellationRequested();
    }

    private static void CheckJson(string? original, string candidate, CancellationToken token)
    {
        try
        {
            ParseJson(candidate, token);
        }
        catch (JsonException ex)
        {
            // Python's JSON reader allows bare NaN and +/-Infinity. Preserve existing nonstandard
            // values during unrelated edits, but do not accept new ones or malformed input.
            var normalized = NormalizeConstants(candidate, out var counts);
            if (normalized != candidate)
            {
                try
                {
                    ParseJson(normalized, token);
                    var previous = NormalizeConstants(original ?? "", out var available);
                    if (counts.All(pair => pair.Value <= available.GetValueOrDefault(pair.Key)))
                    {
                        ParseJson(previous, token);
                        return;
                    }
                    throw new InvalidDataException("JSON cannot introduce NaN or Infinity. Use null or a quoted string instead.");
                }
                catch (JsonException) { }
            }
            throw new InvalidDataException(
                $"Invalid JSON syntax at line {ex.LineNumber + 1}, byte {ex.BytePositionInLine + 1}. Fix the complete document before saving.");
        }
    }

    private static string NormalizeConstants(string text, out Dictionary<string, int> counts)
    {
        counts = new(StringComparer.Ordinal);
        char[]? copy = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                while (++i < text.Length && text[i] != '"')
                    if (text[i] == '\\') i++;
                continue;
            }
            var literal = text[i] switch { 'N' => "NaN", 'I' => "Infinity", '-' => "-Infinity", _ => null };
            if (literal == null || !text.AsSpan(i).StartsWith(literal, StringComparison.Ordinal)) continue;
            var end = i + literal.Length;
            if (i > 0 && !" \r\n\t[:,".Contains(text[i - 1]) ||
                end < text.Length && !" \r\n\t]},".Contains(text[end])) continue;
            counts[literal] = counts.GetValueOrDefault(literal) + 1;
            copy ??= text.ToCharArray();
            copy.AsSpan(i, literal.Length).Fill(' ');
            copy[i] = '0';
            i = end - 1;
        }
        return copy == null ? text : new string(copy);
    }

    private static void CheckYaml(string candidate, CancellationToken token)
    {
        try
        {
            var parser = new Parser(new StringReader(candidate));
            var depth = 0;
            while (parser.MoveNext())
            {
                token.ThrowIfCancellationRequested();
                if (parser.Current is MappingStart or SequenceStart && ++depth > 256)
                    throw new InvalidDataException("YAML nesting exceeds 256 levels.");
                if (parser.Current is MappingEnd or SequenceEnd) depth--;
            }
        }
        catch (YamlException ex)
        {
            // Parser messages can include file contents. Expose only the location.
            throw new InvalidDataException(
                $"Invalid YAML syntax at line {ex.Start.Line}, column {ex.Start.Column}. Fix the complete document before saving.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            // Some unfinished flow collections end the event stream without a source mark.
            throw new InvalidDataException("Invalid YAML syntax. Fix the complete document before saving.");
        }
    }
}
