using System.Text;
using System.Text.RegularExpressions;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

/// <summary>Repository-local excludes and stacked .gitignore files, deepest and last match winning.</summary>
internal sealed class GitIgnore(bool ignoreCase)
{
    private sealed record Rule(string Prefix, bool Exclude, bool DirectoryOnly, bool Anchored, Regex Pattern);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly List<Rule> _rules = new();
    private int _remaining = 1024;
    internal int Count => _rules.Count;
    internal void Pop(int count) => _rules.RemoveRange(count, _rules.Count - count);

    // Git wildmatch operates on bytes, including for '?' and brackets. Case folding is ASCII-only.
    private string Bytes(string text)
    {
        var bytes = Utf8.GetBytes(text);
        if (ignoreCase)
            for (var i = 0; i < bytes.Length; i++)
                if (bytes[i] is >= 65 and <= 90)
                    bytes[i] += 32;
        return Encoding.Latin1.GetString(bytes);
    }

    internal void Add(GitSource source, FileAccessPolicy scope, string prefix, string file)
    {
        if (!source.Observe(scope, file))
            return;
        var text = Utf8.GetString(source.Read(scope, file, 64 * 1024, out _)).TrimStart('\uFEFF');
        Require(!text.Contains('\0'));
        foreach (var raw in text.Split('\n'))
        {
            source.Token.ThrowIfCancellationRequested();
            var pattern = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (pattern.Length == 0 || pattern[0] == '#')
                continue;
            var length = pattern.Length;
            while (length > 0 && pattern[length - 1] == ' ')
            {
                var j = length - 2;
                while (j >= 0 && pattern[j] == '\\')
                    j--;
                if (((length - 2 - j) & 1) != 0)
                    break;
                length--;
            }
            if (length == 0)
                continue;
            var exclude = pattern[0] != '!';
            pattern = pattern[(exclude ? 0 : 1)..length];
            var directory = pattern.EndsWith('/');
            if (directory)
                pattern = pattern[..^1];
            var anchored = pattern.Contains('/');
            if (pattern.StartsWith('/'))
                pattern = pattern[1..];
            if (pattern.Length == 0)
                continue;
            Require(--_remaining >= 0 && pattern.Length <= 512);
            var expression = Translate(Bytes(pattern));
            try
            {
                var matcher = new Regex(expression, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(30));
                _rules.Add(new(prefix, exclude, directory, anchored, matcher));
            }
            catch (ArgumentException) { throw new InvalidDataException(); }
        }
    }

    internal bool Excluded(string path, bool directory)
    {
        var leaf = Bytes(path[(path.LastIndexOf('/') + 1)..]);
        for (var i = _rules.Count - 1; i >= 0; --i)
        {
            var rule = _rules[i];
            if (rule.DirectoryOnly && !directory)
                continue;
            var target = rule.Anchored ? Bytes(path[rule.Prefix.Length..]) : leaf;
            try
            {
                if (rule.Pattern.IsMatch(target))
                    return rule.Exclude;
            }
            catch (RegexMatchTimeoutException) { throw new InvalidDataException(); }
        }
        return false;
    }

    private static string Translate(string pattern)
    {
        var result = new StringBuilder(@"\A");
        for (var i = 0; i < pattern.Length; ++i)
        {
            switch (pattern[i])
            {
                case '\\':
                    Require(++i < pattern.Length);
                    result.Append(Regex.Escape(pattern[i].ToString()));
                    break;
                case '*':
                    var start = i;
                    while (i + 1 < pattern.Length && pattern[i + 1] == '*')
                        i++;
                    if (i > start && (start == 0 || pattern[start - 1] == '/') &&
                        (i + 1 == pattern.Length || pattern[i + 1] == '/'))
                    {
                        if (i + 1 == pattern.Length)
                            result.Append(".*");
                        else
                        {
                            result.Append("(?:[^/]+/)*");
                            ++i;
                        }
                    }
                    else
                        result.Append("[^/]*");
                    break;
                case '?':
                    result.Append("[^/]");
                    break;
                case '[':
                    result.Append("(?!/)[");
                    Require(++i < pattern.Length);
                    if (pattern[i] is '^' or '!')
                    {
                        result.Append('^');
                        i++;
                    }
                    if (i < pattern.Length && pattern[i] == ']')
                    {
                        result.Append(@"\]");
                        i++;
                    }
                    while (i < pattern.Length && pattern[i] != ']')
                    {
                        if (pattern[i] == '\\')
                        {
                            Require(++i < pattern.Length);
                            result.Append(@"\x").Append(((int)pattern[i]).ToString("X2"));
                        }
                        else if (pattern[i] == '[')
                        {
                            Require(i + 1 < pattern.Length && pattern[i + 1] != ':');
                            result.Append(@"\[");
                        }
                        else
                            result.Append(pattern[i]);
                        i++;
                    }
                    Require(i < pattern.Length);
                    result.Append(']');
                    break;
                default:
                    result.Append(Regex.Escape(pattern[i].ToString()));
                    break;
            }
        }
        return result.Append(@"\z").ToString();
    }
}
