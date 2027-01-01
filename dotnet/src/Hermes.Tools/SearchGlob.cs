using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.Tools;

/// <summary>A basename glob or a path relative to the selected root. Wildcards never cross segments except **.</summary>
internal sealed class SearchGlob
{
    private readonly Part[] _parts;
    private readonly bool _nameOnly;
    internal bool DirectoryOnly { get; }

    internal SearchGlob(string pattern, bool ignoreRule = false)
    {
        if (pattern.Length is 0 or > 1024 || pattern.Contains('\0'))
            throw new ArgumentException("Use a nonempty glob of up to 1,024 characters.");
        DirectoryOnly = pattern.EndsWith('/');
        pattern = pattern.TrimEnd('/');
        var anchored = pattern.StartsWith('/') || pattern.StartsWith("./", StringComparison.Ordinal);
        if (anchored) pattern = pattern[(pattern[0] == '/' ? 1 : 2)..];
        var segments = pattern.Split('/');
        if (segments.Any(s => s is "" or "." or ".."))
            throw new ArgumentException("Use a path within the search root, separated by forward slashes.");
        _nameOnly = !anchored && segments.Length == 1;
        _parts = segments.Select(segment => new Part(segment, ignoreRule)).ToArray();
    }

    internal bool Matches(FileSystemInfo entry, string root)
    {
        if (DirectoryOnly && entry is not DirectoryInfo) return false;
        if (_nameOnly) return _parts[0].Matches(entry.Name);
        var path = Path.GetRelativePath(root, entry.FullName).Split(Path.DirectorySeparatorChar);
        // Remember only the most recent **. On a mismatch, let it consume one more
        // directory and retry the suffix without recursion or expanding alternatives.
        int p = 0, i = 0, star = -1, restart = 0;
        while (i < path.Length)
        {
            if (p < _parts.Length && _parts[p].Recursive)
            {
                star = p++;
                restart = i;
                if (p == _parts.Length) return true;
            }
            else if (p < _parts.Length && _parts[p].Matches(path[i]))
            {
                p++;
                i++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                i = ++restart;
            }
            else return false;
        }
        return p == _parts.Length;
    }

    private sealed class Part
    {
        private readonly string _pattern;
        private readonly Regex? _expression;
        internal bool Recursive => _pattern == "**";

        internal Part(string pattern, bool ignoreRule)
        {
            _pattern = pattern;
            if (!pattern.Contains('[') && !pattern.Contains('\\') && (ignoreRule || !pattern.Contains('{'))) return;

            var body = new StringBuilder(@"\A");
            for (var i = 0; i < pattern.Length; i++)
            {
                switch (pattern[i])
                {
                    case '*': body.Append(".*"); break;
                    case '?': body.Append('.'); break;
                    case '\\' when i + 1 < pattern.Length:
                        body.Append(Regex.Escape(pattern[++i].ToString()));
                        break;
                    case '[':
                        i = CharacterClass(pattern, i + 1, body);
                        break;
                    case '{' when !ignoreRule && pattern.IndexOf('}', i + 1) is var end && end > i + 1 &&
                        pattern.AsSpan(i + 1, end - i - 1).Contains(','):
                        var options = pattern[(i + 1)..end].Split(',');
                        if (options.Length > 16 || options.Any(s => s.IndexOfAny(['{', '*', '?', '[', '\\']) >= 0))
                            throw new ArgumentException("Use up to 16 literal alternatives in a filename glob.");
                        body.Append("(?:").AppendJoin('|', options.Select(Regex.Escape)).Append(')');
                        i = end;
                        break;
                    default: body.Append(Regex.Escape(pattern[i].ToString())); break;
                }
            }
            var optionsFlags = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
            if (OperatingSystem.IsWindows()) optionsFlags |= RegexOptions.IgnoreCase;
            try { _expression = new Regex(body.Append(@"\z").ToString(), optionsFlags, TimeSpan.FromMilliseconds(50)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                throw new ArgumentException("Invalid or overly complex filename glob.");
            }
        }

        internal bool Matches(string name) =>
            _expression?.IsMatch(name) ?? FileSystemName.MatchesSimpleExpression(_pattern, name, OperatingSystem.IsWindows());

        private static int CharacterClass(string pattern, int first, StringBuilder body)
        {
            body.Append('[');
            if (first < pattern.Length && pattern[first] is '!' or '^')
            {
                body.Append('^');
                first++;
            }
            for (var i = first; i < pattern.Length; i++)
            {
                var ch = pattern[i];
                if (ch == ']' && i > first)
                {
                    body.Append(']');
                    return i;
                }
                if (ch == '-' && i > first && i + 1 < pattern.Length && pattern[i + 1] != ']')
                    body.Append('-');
                else
                {
                    if (ch == '\\' && i + 1 < pattern.Length) ch = pattern[++i];
                    body.Append(@"\u").Append(((int)ch).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            throw new ArgumentException("Close each bracket in a filename glob or escape a literal '['.");
        }
    }
}
