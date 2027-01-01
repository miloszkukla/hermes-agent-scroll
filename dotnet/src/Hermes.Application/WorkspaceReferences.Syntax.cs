using System.Globalization;

namespace Hermes.Application;

public static partial class WorkspaceReferences
{
    private sealed record Selection(string Kind, string Path, int? StartLine, int? EndLine);
    internal sealed record Word(string? Kind, string Fragment, int Start, int Length);

    private static bool Boundary(string text, int at) =>
        at == 0 || text[at - 1] is not ('_' or '/' or '\\') && !char.IsLetterOrDigit(text[at - 1]);

    private static int Next(string text, int start, out string kind)
    {
        for (int at = text.IndexOf('@', start); at >= 0; at = text.IndexOf('@', at + 1))
        {
            if (!Boundary(text, at)) continue;
            var suffix = text.AsSpan(at + 1);
            kind = suffix.StartsWith("file:", StringComparison.Ordinal) ? "file" :
                suffix.StartsWith("folder:", StringComparison.Ordinal) ? "folder" : "";
            int length = kind.Length + 1;
            if (kind.Length != 0 && suffix.Length > length && !char.IsWhiteSpace(suffix[length])) return at;
        }
        kind = "";
        return -1;
    }

    public static bool HasReferences(string text) => !string.IsNullOrEmpty(text) && Next(text, 0, out _) >= 0;

    private static bool Quote(char c) => c is '`' or '"' or '\'';
    private static bool Punctuation(char c) => c is ',' or '.' or ';' or '!' or '?';

    private static int BareEnd(string text, int start)
    {
        int end = start, round = 0, square = 0, curly = 0;
        for (; end < text.Length && !char.IsWhiteSpace(text[end]); end++)
        {
            switch (text[end])
            {
                case '(': round++; break;
                case ')': round--; break;
                case '[': square++; break;
                case ']': square--; break;
                case '{': curly++; break;
                case '}': curly--; break;
            }
        }
        while (end > start)
        {
            char c = text[end - 1];
            if (c == ')' && round < 0) round++;
            else if (c == ']' && square < 0) square++;
            else if (c == '}' && curly < 0) curly++;
            else if (c == '.')
            {
                int first = end - 1;
                while (first > start && text[first - 1] == '.') first--;
                if (first == start || text[first - 1] == '/') break;
                end = first;
                continue;
            }
            else if (!Punctuation(c)) break;
            end--;
        }
        return end;
    }

    private static List<Selection> Parse(string text)
    {
        var items = new List<Selection>();
        int end = 0;
        while (Next(text, end, out var kind) is var at && at >= 0)
        {
            if (items.Count >= ReferenceLimit)
                throw new InvalidDataException("Choose up to 16 workspace references per message.");
            int start = at + kind.Length + 2;
            string path;
            string? range = null;
            if (Quote(text[start]))
            {
                int closing = text.IndexOf(text[start], start + 1);
                if (closing < 0 || closing - start > PathLimit + 1) throw InvalidPath();
                path = text[(start + 1)..closing];
                end = closing + 1;
                if (end < text.Length && text[end] == ':')
                {
                    int colon = end;
                    end = BareEnd(text, colon);
                    range = text[(colon + 1)..end];
                }
                else if (end < text.Length && !char.IsWhiteSpace(text[end]) && !Punctuation(text[end]) &&
                    text[end] is not (')' or ']' or '}')) throw InvalidPath();
            }
            else
            {
                end = BareEnd(text, start);
                if (end - start > PathLimit + 32) throw InvalidPath();
                int colon = text.IndexOf(':', start, end - start);
                path = text[start..(colon < 0 ? end : colon)];
                if (colon >= 0) range = text[(colon + 1)..end];
            }
            int? first = null, last = null;
            if (range != null)
            {
                int dash = range.IndexOf('-');
                if (kind != "file" || range.Length > 21 ||
                    !Positive(dash < 0 ? range : range[..dash], out int a) ||
                    !Positive(dash < 0 ? range : range[(dash + 1)..], out int b) || b < a)
                    throw new InvalidDataException("Use a positive file line number or an inclusive range such as :2-5.");
                first = a;
                last = b;
            }
            if (path.Length is 0 or > PathLimit) throw InvalidPath();
            items.Add(new(kind, path, first, last));
        }
        return items;

        static bool Positive(string value, out int result) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result > 0;
    }

    private static InvalidDataException InvalidPath() =>
        new("Use a relative local workspace path. Quote paths containing spaces and omit parent segments.");

    internal static Word? Completion(string text, int caret)
    {
        if (caret < 1 || caret > text.Length || text.Length > MessageLimit) return null;
        int min = Math.Max(0, caret - PathLimit - 10);
        for (int at = caret - 1; at >= min; at--)
        {
            if (text[at] is '\r' or '\n') break;
            if (text[at] != '@' || !Boundary(text, at)) continue;
            var word = text[(at + 1)..caret];
            string? kind = word == "file" || word.StartsWith("file:", StringComparison.Ordinal) ? "file" :
                word == "folder" || word.StartsWith("folder:", StringComparison.Ordinal) ? "folder" : null;
            int value = kind == null ? at + 1 : Math.Min(caret, at + kind.Length + 2);
            int end;
            string fragment;
            if (value < caret && Quote(text[value]) && kind != null)
            {
                int closing = text.IndexOf(text[value], value + 1);
                if (closing >= 0 && (closing < caret - 1 ||
                    text.AsSpan(value, closing - value).ContainsAny('\n', '\r'))) return null;
                end = closing < 0 ? caret : closing + 1;
                fragment = text[(value + 1)..(closing == caret - 1 ? closing : caret)];
            }
            else
            {
                fragment = text[value..caret];
                if (fragment.Any(char.IsWhiteSpace)) return null;
                end = BareEnd(text, value);
                int colon = text.IndexOf(':', value, end - value);
                if (colon >= 0) end = colon;
            }
            if (end < caret || end - at > PathLimit + 10 || fragment.Contains(':')) return null;
            return new(kind, fragment, at, end - at);
        }
        return null;
    }

    private static string? Insertion(string path)
    {
        if (!path.Any(c => char.IsWhiteSpace(c) || Quote(c) || "()[]{}<>".Contains(c)) &&
            !Punctuation(path[^1])) return path;
        foreach (var quote in "`\"'")
            if (!path.Contains(quote)) return quote + path + quote;
        return null;
    }
}
