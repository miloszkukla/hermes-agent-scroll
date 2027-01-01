using System.Diagnostics;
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
    private sealed record Ignore(string Folder, SearchGlob Pattern, bool Include);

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
        internal int SkippedFolders { get; set; }
        internal bool Excluded { get; set; }

        internal bool Available(long bytes = 0)
        {
            token.ThrowIfCancellationRequested();
            _bytes += bytes;
            if (++_visited > 50_000 || _bytes > 64 * 1024 * 1024 || _timer.Elapsed > TimeSpan.FromSeconds(10))
                Reason = "Search budget reached. Narrow the path or file glob.";
            return Reason == null;
        }
    }

    private IReadOnlyList<Ignore>? IgnoreRules(string folder, IReadOnlyList<Ignore> inherited, SearchBudget budget)
    {
        var path = Path.Join(folder, ".gitignore");
        if (!File.Exists(path))
            return inherited;
        try
        {
            var rules = new List<Ignore>(inherited);
            foreach (var line in scope.ReadText(path, 64 * 1024).ReplaceLineEndings("\n").Split('\n'))
            {
                var value = line.TrimEnd(' ');
                if (line.Length > value.Length && value.EndsWith('\\')) value += " ";
                if (value.Length == 0 || value.StartsWith('#'))
                    continue;
                var include = value.StartsWith('!');
                var pattern = include ? value[1..] : value;
                if (pattern is "" or "/") continue;
                if (rules.Count >= 512) throw new InvalidDataException();
                if (!budget.Available()) return null;
                rules.Add(new(folder, new SearchGlob(pattern, ignoreRule: true), include));
            }
            return rules;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            // Never silently widen a search when a subtree's ignore rules cannot be applied.
            budget.SkippedFolders++;
            return null;
        }
    }

    private static bool Ignored(FileSystemInfo item, IReadOnlyList<Ignore> rules)
    {
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (rule.Pattern.Matches(item, rule.Folder))
                return !rule.Include;
        }
        return false;
    }

    private IEnumerable<FileSystemInfo> Candidates(string path, SearchGlob glob, bool directories, SearchBudget budget)
    {
        if (!Directory.Exists(path))
        {
            if (!FileAccessPolicy.IsRegular(path))
                throw new IOException("Choose a workspace directory or a regular file.");
            var file = new FileInfo(path);
            if (glob.Matches(file, scope.Root))
                yield return file;
            yield break;
        }

        // Explicit roots may be hidden or ignored themselves. Their descendants still
        // inherit filename filters from every .gitignore inside the selected workspace.
        var parents = new Stack<string>();
        for (var folder = path; folder != scope.Root;)
        {
            folder = Path.GetDirectoryName(folder) ?? throw new IOException("Invalid search root.");
            parents.Push(folder);
        }
        IReadOnlyList<Ignore> inherited = [];
        while (parents.TryPop(out var parent))
        {
            if (IgnoreRules(parent, inherited, budget) is not { } ancestorRules) yield break;
            inherited = ancestorRules;
        }
        var pending = new Stack<(string Folder, IReadOnlyList<Ignore> Rules)>();
        pending.Push((path, inherited));
        while (pending.TryPop(out var next))
        {
            if (IgnoreRules(next.Folder, next.Rules, budget) is not { } rules) continue;
            foreach (var entry in Entries(next.Folder))
            {
                if (!budget.Available())
                    yield break;
                if (entry.Name.StartsWith('.') || entry.Attributes.HasFlag(FileAttributes.Hidden) ||
                    entry is DirectoryInfo && Pruned.Contains(entry.Name) || Ignored(entry, rules))
                {
                    budget.Excluded = true;
                    continue;
                }
                if (entry is DirectoryInfo) pending.Push((entry.FullName, rules));
                if ((directories || entry is FileInfo) && glob.Matches(entry, path))
                    yield return entry;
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
        var filter = new SearchGlob(glob);
        if (filter.DirectoryOnly && regex != null)
            throw new ArgumentException("Use path to choose a folder and file_glob to filter file names.");
        var candidates = Candidates(path, filter, regex == null, budget);
        if (order == "modified")
            candidates = candidates.OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.FullName, StringComparer.Ordinal);

        var matches = new List<SearchHit>();
        var files = new List<string>();
        var counts = new Dictionary<string, int>();
        var total = 0;
        var characters = 0;
        var full = false;
        bool TakeNext(int length)
        {
            if (++total <= offset) return false;
            if (total > offset + limit || characters + length > OutputBudget)
            {
                full = true;
                budget.Reason ??= "Result limit reached. Continue with offset or narrow the search.";
                return false;
            }
            characters += length;
            return true;
        }

        foreach (var entry in candidates)
        {
            token.ThrowIfCancellationRequested();
            var relative = scope.Relative(entry.FullName);
            if (regex == null)
            {
                if (TakeNext(relative.Length)) files.Add(relative);
                if (full) break;
                continue;
            }
            if (entry is not FileInfo file) continue;
            string text;
            try
            {
                if (file.Length > MaxFileBytes || SqlitePreview.IsDatabase(file.FullName) || SqlitePreview.IsSidecar(file.FullName))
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
                var value = total < offset || context == 0 ? line : window.Surrounding(lineNumber);
                if (value.Length > 4_000)
                    value = value[..(char.IsHighSurrogate(value[3998]) ? 3998 : 3999)] + "…";
                if (TakeNext(value.Length + relative.Length))
                    matches.Add(new SearchHit(relative, lineNumber, value));
                if (full) break;
            }
            if (count > 0 && output != "content" && TakeNext(relative.Length))
            {
                if (output == "count") counts[relative] = count;
                else files.Add(relative);
            }
            if (full) break;
        }
        var warnings = new List<string>();
        if (budget.Skipped > 0)
            warnings.Add($"Skipped {budget.Skipped} unreadable, binary or oversized files.");
        if (budget.SkippedFolders > 0)
            warnings.Add($"Skipped {budget.SkippedFolders} {(budget.SkippedFolders == 1 ? "folder" : "folders")} with unreadable, invalid or excessive ignore rules.");
        if (total == 0 && budget.Excluded)
            warnings.Add("Hidden, generated or ignored paths were excluded. Select an allowed file or folder directly to search it.");
        return ToolJson.Result(new
        {
            total_count = total, truncated = budget.Reason != null, limit_reason = budget.Reason,
            total_count_is_lower_bound = budget.Reason != null,
            matches = matches.Count > 0 ? matches : null, files = files.Count > 0 ? files : null,
            counts = counts.Count > 0 ? counts : null,
            warning = warnings.Count > 0 ? string.Join(' ', warnings) : null
        });
    }

}
