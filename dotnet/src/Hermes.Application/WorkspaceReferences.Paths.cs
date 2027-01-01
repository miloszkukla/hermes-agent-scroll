using System.Diagnostics;
using Hermes.Tools;

namespace Hermes.Application;

public static partial class WorkspaceReferences
{
    internal sealed partial class Reader
    {
        private sealed record Rule(string Folder, SearchGlob Pattern, bool Include);
        private sealed record Entry(string Relative, string Name, bool Folder, long Bytes);
        private static readonly HashSet<string> Pruned = new(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", "__pycache__", "venv", "bin", "obj", "target"
        };
        private readonly Dictionary<string, IReadOnlyList<Rule>> _rules = new(StringComparer.Ordinal);
        private readonly long _started = Stopwatch.GetTimestamp();
        private int _visited, _ruleCount;
        private bool _limited;

        private static bool Ignored(FileSystemInfo item, IReadOnlyList<Rule> rules)
        {
            for (int i = rules.Count - 1; i >= 0; i--)
                if (rules[i].Pattern.Matches(item, rules[i].Folder)) return !rules[i].Include;
            return false;
        }

        private IReadOnlyList<Rule> Rules(string folder)
        {
            _token.ThrowIfCancellationRequested();
            if (_rules.TryGetValue(folder, out var cached)) return cached;
            IReadOnlyList<Rule> parent = [];
            if (folder != _scope.Root)
            {
                parent = Rules(Path.GetDirectoryName(folder) ?? throw InvalidPath());
                if (Ignored(new DirectoryInfo(folder), parent)) throw InvalidPath();
            }
            var ignore = Path.Combine(folder, ".gitignore");
            if (!File.Exists(ignore)) return _rules[folder] = parent;
            var bytes = _scope.ReadBytes(ignore, Math.Min(_remaining, 64 * 1024));
            _remaining -= bytes.Length;
            var items = new List<Rule>(parent);
            foreach (var line in FileAccessPolicy.Decode(bytes).ReplaceLineEndings("\n").Split('\n'))
            {
                _token.ThrowIfCancellationRequested();
                var value = line.TrimEnd(' ');
                if (value.Length < line.Length && value.EndsWith('\\')) value += " ";
                if (value.Length == 0 || value.StartsWith('#')) continue;
                bool include = value.StartsWith('!');
                var pattern = include ? value[1..] : value;
                if (pattern is "" or "/") continue;
                if (++_ruleCount > 512) throw InvalidPath();
                items.Add(new(folder, new SearchGlob(pattern, ignoreRule: true), include));
            }
            return _rules[folder] = items;
        }

        private IEnumerable<Entry> Walk(string root, bool recursive)
        {
            var pending = new Queue<(string Path, int Depth)>();
            pending.Enqueue((root, 0));
            while (pending.TryDequeue(out var next))
            {
                var rules = Rules(next.Path);
                var folder = new DirectoryInfo(_scope.Resolve(next.Path));
                foreach (var item in folder.EnumerateFileSystemInfos())
                {
                    _token.ThrowIfCancellationRequested();
                    if (++_visited > 4096 || Stopwatch.GetElapsedTime(_started) > TimeSpan.FromSeconds(5))
                    {
                        _limited = true;
                        yield break;
                    }
                    if ((item.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                        !Eligible(item.Name) || LocalData(item.FullName) || Ignored(item, rules)) continue;
                    bool directory = item is DirectoryInfo;
                    string path;
                    long bytes = 0;
                    try
                    {
                        path = _scope.Resolve(item.FullName);
                        if (!directory)
                        {
                            if (!FileAccessPolicy.IsRegular(path)) continue;
                            WorkspaceCandidate.CheckTarget(path, "");
                            bytes = ((FileInfo)item).Length;
                        }
                    }
                    catch (Exception ex) when (FileFailure(ex) || ex is InvalidDataException) { continue; }
                    var relative = _scope.Relative(path);
                    if (relative.Length > PathLimit || relative.AsSpan().Count('/') >= 32 ||
                        directory && Pruned.Contains(item.Name)) continue;
                    yield return new(relative, item.Name, directory, bytes);
                    if (!recursive || !directory) continue;
                    if (next.Depth >= 12) _limited = true;
                    else pending.Enqueue((path, next.Depth + 1));
                }
            }
        }

        private string Listing(string root)
        {
            _limited = false;
            var entries = Walk(root, true).Take(201).OrderBy(item => item.Relative, StringComparer.Ordinal).ToArray();
            var lines = entries.Take(200).Select(item => item.Folder ? item.Relative + "/" : $"{item.Relative} ({item.Bytes} bytes)").ToList();
            if (entries.Length > 200 || _limited) lines.Add("[Listing limited]");
            return lines.Count == 0 ? "[No visible entries]" : string.Join('\n', lines);
        }

        internal IReadOnlyList<WorkspaceReferenceSuggestion> Suggest(Word word)
        {
            string query = word.Fragment;
            int slash = query.LastIndexOf('/');
            string folder = Resolve(slash < 0 ? "." : query[..(slash + 1)], true);
            string fragment = query[(slash + 1)..];
            if (fragment.Length > 128 || fragment.StartsWith('.') || fragment.Contains('\\') || UnsafeText(fragment)) return [];
            bool fuzzy = slash < 0 && fragment.Length >= 2 && word.Kind != "folder";
            return Walk(folder, fuzzy)
                .Where(entry => word.Kind == null || entry.Folder == (word.Kind == "folder"))
                .Select(entry => (Entry: entry, Rank: Score(entry.Name, fragment, fuzzy)))
                .Where(match => match.Rank >= 0)
                .OrderBy(match => fuzzy ? match.Rank : 0).ThenBy(match => fuzzy && !match.Entry.Folder)
                .ThenBy(match => fuzzy ? match.Entry.Relative.Length : 0)
                .ThenBy(match => match.Entry.Relative, StringComparer.Ordinal)
                .Select(match =>
                {
                    var item = match.Entry;
                    var display = item.Relative + (item.Folder ? "/" : "");
                    var path = Insertion(display);
                    var kind = item.Folder ? "folder" : "file";
                    return path == null ? null : new WorkspaceReferenceSuggestion($"@{kind}:{path}", display, kind, word.Start, word.Length);
                })
                .OfType<WorkspaceReferenceSuggestion>().Take(20).ToArray();
        }

        private static int Score(string name, string fragment, bool fuzzy)
        {
            if (name.Equals(fragment, StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.StartsWith(fragment, StringComparison.OrdinalIgnoreCase)) return 1;
            if (!fuzzy) return -1;
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return 2;
            int at = 0;
            foreach (char c in name)
                if (char.ToUpperInvariant(c) == char.ToUpperInvariant(fragment[at]) && ++at == fragment.Length)
                    return 3;
            return -1;
        }
    }
}
