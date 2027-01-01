using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Core;

namespace Hermes.Tools;

internal sealed partial class WorkspaceFiles
{
    private static readonly HashSet<string> Pruned = new(StringComparer.OrdinalIgnoreCase)
    {
        ".venv", "venv", "__pycache__", "node_modules", ".idea", ".vs", "target", "bin", "obj", ".cache"
    };

    private sealed record SearchHit(string Path, int Line, string Content);
    private sealed record Ignore(string Folder, string Pattern, bool DirectoryOnly, bool Include);

    // Keep at most ten preceding and ten following lines. Repeated matches should not rescan the document.
    private sealed class ContextWindow(StringReader reader, int radius)
    {
        private readonly Queue<string> _before = new(radius);
        private readonly Queue<string> _after = new(radius + 1);
        private string? _current;

        internal string? Next()
        {
            if (radius == 0)
                return reader.ReadLine();
            if (_current != null)
            {
                if (_before.Count == radius)
                    _before.Dequeue();
                _before.Enqueue(_current);
            }
            while (_after.Count <= radius && reader.ReadLine() is { } next)
                _after.Enqueue(next);
            return _current = _after.Count == 0 ? null : _after.Dequeue();
        }

        internal string Surrounding(int line)
        {
            var result = new StringBuilder();
            var number = line - _before.Count;
            foreach (var value in _before.Append(_current!).Concat(_after))
            {
                if (result.Length > 0) result.Append('\n');
                result.Append(number++).Append('|');
                var room = Math.Min(4000 - result.Length, 4000 / (2 * radius + 1));
                if (room < 1) break;
                if (value.Length > room)
                    result.Append(value, 0, room - 1).Append('…');
                else result.Append(value);
            }
            return result.ToString();
        }
    }

    private sealed class SearchBudget(CancellationToken token)
    {
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private int _visited;
        private long _bytes;
        internal string? Reason { get; set; }
        internal int Skipped { get; set; }

        internal bool Available(long bytes = 0)
        {
            token.ThrowIfCancellationRequested();
            _bytes += bytes;
            if (++_visited > 50_000 || _bytes > 64 * 1024 * 1024 || _timer.Elapsed > TimeSpan.FromSeconds(10))
                Reason = "Search budget reached. Narrow the path or file glob.";
            return Reason == null;
        }
    }

    private static bool Glob(string glob, string path)
    {
        var relative = path.Replace(Path.DirectorySeparatorChar, '/');
        if (!glob.Contains('/'))
            relative = Path.GetFileName(relative);
        bool Match(string expression) => FileSystemName.MatchesSimpleExpression(expression, relative, OperatingSystem.IsWindows());
        return Match(glob) || glob.StartsWith("**/", StringComparison.Ordinal) && Match(glob[3..]);
    }

    private IReadOnlyList<Ignore> IgnoreRules(string folder, IReadOnlyList<Ignore> inherited)
    {
        var path = Path.Join(folder, ".gitignore");
        if (!File.Exists(path) || inherited.Count >= 256)
            return inherited;
        try
        {
            var rules = new List<Ignore>(inherited);
            foreach (var line in scope.ReadText(path, 64 * 1024).ReplaceLineEndings("\n").Split('\n'))
            {
                var value = line.Trim();
                if (value.Length is 0 or > 256 || value.StartsWith('#'))
                    continue;
                var pattern = value.TrimStart('!').Trim('/');
                if (pattern.Length > 0)
                    rules.Add(new(folder, pattern, value.EndsWith('/'), value.StartsWith('!')));
                if (rules.Count == 256)
                    break;
            }
            return rules;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return inherited;
        }
    }

    private static bool Ignored(FileSystemInfo item, IReadOnlyList<Ignore> rules)
    {
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (rule.DirectoryOnly && item is not DirectoryInfo)
                continue;
            var subject = rule.Pattern.Contains('/') ? Path.GetRelativePath(rule.Folder, item.FullName) : item.Name;
            if (Glob(rule.Pattern, subject))
                return !rule.Include;
        }
        return false;
    }

    private IEnumerable<FileInfo> Candidates(string path, string glob, SearchBudget budget)
    {
        if (!Directory.Exists(path))
        {
            if (!FileAccessPolicy.IsRegular(path))
                throw new IOException("Choose a workspace directory or a regular file.");
            if (Glob(glob, scope.Relative(path)))
                yield return new FileInfo(path);
            yield break;
        }

        var pending = new Stack<(string Folder, IReadOnlyList<Ignore> Rules)>();
        pending.Push((path, []));
        while (pending.TryPop(out var next))
        {
            var rules = IgnoreRules(next.Folder, next.Rules);
            foreach (var entry in Entries(next.Folder))
            {
                if (!budget.Available())
                    yield break;
                if (Ignored(entry, rules))
                    continue;
                if (entry is DirectoryInfo)
                {
                    if (!Pruned.Contains(entry.Name))
                        pending.Push((entry.FullName, rules));
                }
                else if (entry is FileInfo file && Glob(glob, scope.Relative(entry.FullName)))
                {
                    yield return file;
                }
            }
        }
    }

    internal ToolResult Search(JsonElement args, CancellationToken token)
    {
        var pattern = args.Require("pattern", allowEmpty: true);
        var target = args.Text("target") ?? "content";
        var output = args.Text("output_mode") ?? "content";
        var order = args.Text("order") ?? "discovery";
        var path = scope.Resolve(args.Text("path") ?? ".");
        var glob = target == "files" ? pattern : args.Text("file_glob") ?? "*";
        var limit = args.Number("limit", 50, 1, 200);
        var offset = args.Number("offset", 0, 0, 100_000);
        var context = args.Number("context", 0, 0, 10);
        if (target is not ("content" or "files") || output is not ("content" or "count" or "files_only") ||
            order is not ("discovery" or "modified"))
            throw new ArgumentException("Unsupported search mode or sort order.");
        if (pattern.Length is 0 or > 1024 || glob.Length is 0 or > 1024)
            throw new ArgumentException("Search patterns and globs must be 1–1,024 characters.");
        var regex = target == "files" ? null : new Regex(pattern,
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        var budget = new SearchBudget(token);
        var candidates = Candidates(path, glob, budget);
        if (order == "modified")
            candidates = candidates.OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.FullName, StringComparer.Ordinal);

        var matches = new List<SearchHit>();
        var files = new List<string>();
        var counts = new Dictionary<string, int>();
        var total = 0;
        var characters = 0;
        bool TakeNext()
        {
            if (++total > offset + limit || characters > OutputBudget)
            {
                budget.Reason = "Result limit reached. Continue with offset or narrow the search.";
                return false;
            }
            return total > offset;
        }

        foreach (var file in candidates)
        {
            token.ThrowIfCancellationRequested();
            var relative = scope.Relative(file.FullName);
            if (regex == null)
            {
                if (TakeNext()) files.Add(relative);
                if (budget.Reason != null) break;
                continue;
            }
            string text;
            try
            {
                if (file.Length > MaxFileBytes)
                {
                    budget.Skipped++;
                    continue;
                }
                if (!budget.Available(file.Length))
                    break;
                var source = WorkspaceText.Load(file.FullName, scope.ReadBytes(file.FullName, MaxFileBytes));
                text = WorkspaceText.ForModel(file.FullName, source.Content);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                budget.Skipped++;
                continue;
            }
            var count = 0;
            var lineNumber = 0;
            using var reader = new StringReader(text);
            var window = new ContextWindow(reader, output == "content" ? context : 0);
            while (window.Next() is { } line)
            {
                token.ThrowIfCancellationRequested();
                lineNumber++;
                if (!regex.IsMatch(line)) continue;
                count++;
                if (output == "files_only") break;
                if (output == "count") continue;
                if (TakeNext())
                {
                    var value = context == 0 ? line : window.Surrounding(lineNumber);
                    if (value.Length > 4_000)
                        value = value[..3999] + "…";
                    matches.Add(new SearchHit(relative, lineNumber, value));
                    characters += value.Length + relative.Length;
                }
                if (budget.Reason != null) break;
            }
            if (count > 0 && output != "content" && TakeNext())
            {
                if (output == "count") counts[relative] = count;
                else files.Add(relative);
            }
            if (budget.Reason != null) break;
        }
        return ToolJson.Result(new
        {
            total_count = total, truncated = budget.Reason != null, limit_reason = budget.Reason,
            total_count_is_lower_bound = budget.Reason != null,
            matches = matches.Count > 0 ? matches : null, files = files.Count > 0 ? files : null,
            counts = counts.Count > 0 ? counts : null,
            warning = budget.Skipped > 0 ? $"Skipped {budget.Skipped} unreadable, binary or oversized files." : null
        });
    }

}
