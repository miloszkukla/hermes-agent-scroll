using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Hermes.Tools;

public sealed class AgentsFilePreview
{
    private readonly object _key;
    [JsonIgnore] public string Markdown { get; }
    [JsonIgnore] public string Diff { get; }
    public bool Changed => Diff.Length != 0;

    internal bool BelongsTo(object key) => ReferenceEquals(key, _key);

    internal AgentsFilePreview(object key, string markdown, string diff)
    {
        _key = key;
        Markdown = markdown;
        Diff = diff;
    }
}

public sealed partial class AgentsFile
{
    private const string Start = "<!-- hermes:init:start -->";
    private const string End = "<!-- hermes:init:end -->";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [GeneratedRegex(@"hermes\s*:\s*init", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Reserved();

    private sealed record Region(int From, int To, string Newline);

    // Only an exact pair on its own lines grants permission to replace a region. A marker
    // mentioned in a documentation example must never be treated as the owner's boundary.
    private static Region? ManagedRegion(string text)
    {
        if (!Reserved().IsMatch(text)) return null;
        int start = text.IndexOf(Start, StringComparison.Ordinal);
        int end = text.IndexOf(End, StringComparison.Ordinal);
        if (start < 0 || end <= start || Reserved().Count(text) != 2 ||
            start > 0 && text[start - 1] is not ('\r' or '\n') ||
            text[start + Start.Length] is not ('\r' or '\n') || text[end - 1] is not ('\r' or '\n') ||
            end + End.Length < text.Length && text[end + End.Length] is not ('\r' or '\n') ||
            InsideExample(text.AsSpan(0, start)) || InsideExample(text.AsSpan(0, end)))
            throw new InvalidDataException("AGENTS.md contains ambiguous Hermes init markers. Review them manually.");

        string newline = Newline(text.AsSpan(start + Start.Length));
        int from = start + Start.Length + newline.Length;
        int to = end - (text.AsSpan(0, end).EndsWith("\r\n") ? 2 : 1);
        if (from >= to || text.AsSpan(from, to - from).IsWhiteSpace())
            throw new InvalidDataException("The generated AGENTS.md section is empty or incomplete.");
        return new(from, to, newline);
    }

    private static bool InsideExample(ReadOnlySpan<char> text)
    {
        char fence = '\0';
        int width = 0;
        foreach (var row in text.EnumerateLines())
        {
            var line = row.TrimStart();
            if (line.Length < 3 || line[0] is not ('\u0060' or '~')) continue;
            int n = 1;
            while (n < line.Length && line[n] == line[0]) n++;
            if (n < 3) continue;
            if (fence == '\0') (fence, width) = (line[0], n);
            else if (line[0] == fence && n >= width && line[n..].IsWhiteSpace()) fence = '\0';
        }
        return fence != '\0' || text.LastIndexOf("<!--") > text.LastIndexOf("-->");
    }

    private static string Newline(ReadOnlySpan<char> text)
    {
        int first = text.IndexOfAny('\r', '\n');
        return first < 0 || text[first] == '\n' ? "\n" : text[first..].StartsWith("\r\n") ? "\r\n" : "\r";
    }

    private static void CheckText(string text)
    {
        if (text.Length > MaxBytes || text.Any(c => c is not ('\r' or '\n' or '\t') && FileAccessPolicy.UnsafeControl(c)))
            throw new InvalidDataException("AGENTS.md must fit in 64 KiB and contain no hidden controls.");
    }

    public AgentsFilePreview Preview(string markdown)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markdown);
        CheckText(markdown);
        if (Reserved().IsMatch(markdown) || markdown.StartsWith('\uFEFF') || Utf8.GetByteCount(markdown) > MaxBytes)
            throw new InvalidDataException("Supply only the section body, without init markers or a byte order mark.");

        lock (_gate)
        {
            VerifyCore();
            var text = _source.Content;
            string newline = _region?.Newline ?? Newline(text);
            string body = markdown.Trim('\r', '\n').ReplaceLineEndings(newline);
            string result;
            if (_region is { } region)
            {
                if (body == ManagedBody!.ReplaceLineEndings(newline))
                    return new(_previewKey, text, "");
                result = string.Concat(text.AsSpan(0, region.From), body, text.AsSpan(region.To));
            }
            else
            {
                bool terminated = text.Length == 0 || text[^1] is '\r' or '\n';
                int trailing = text.EndsWith("\r\n", StringComparison.Ordinal) ? 2 : 1;
                bool blank = terminated && text.Length > trailing && text[^(trailing + 1)] is '\r' or '\n';
                string gap = text.Length == 0 || blank ? "" : terminated ? newline : newline + newline;
                result = text + gap + Start + newline + body + newline + End + (terminated ? newline : "");
            }
            if (_source.Encoding.GetByteCount(result) + _source.Encoding.Preamble.Length > MaxBytes)
                throw new InvalidDataException("The complete AGENTS.md would exceed 64 KiB.");
            _ = ManagedRegion(result) ?? throw new InvalidDataException("Invalid generated section.");
            return new(_previewKey, result, TextPatch.Diff("AGENTS.md", Existing, result));
        }
    }
}
