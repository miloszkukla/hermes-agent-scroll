using Hermes.Core;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

internal sealed partial class WorktreeRegistry
{
    internal async Task<WorktreeAudit> AuditAsync(string? id)
    {
        var info = id == null ? Report.Worktrees.FirstOrDefault(e => e.Current)
            : Report.Worktrees.SingleOrDefault(e => e.Id == id);
        if (info == null) throw new ArgumentException("Select an exact worktree ID.");
        if (!Report.Complete) return Unknown();
        var entry = _entries.Single(e => e.Info.Id == info.Id);
        string root = info.Path!;
        if (!info.Current)
        {
            await ConsentAsync(new ApprovalRequest("audit_worktree", "Visit this checkout for a read-only audit?",
                $"Checkout\n{root}\n\nShared metadata\n{Common.Root}\n\nCommit   {info.Commit}\n" +
                "Check reciprocal pointers, index entries, local ignore rules and files in this checkout only. " +
                "No contents will be sent or displayed. No fetch, hook, helper or cleanup will run."))
                .ConfigureAwait(false);
        }

        try
        {
            if (!_pins.TryBindRoot(root, out _))
                return new(info with { State = WorktreeState.Missing, Note = "The registered location was absent at inspection." },
                    null, null, null);
            if (!info.Main) Require(Forward(root).Equals(entry.Admin.Root, Comparison));
            Require(!entry.Catalog.Filters && !entry.Catalog.ExternalExcludes);
            var counts = Examine(entry);
            var state = counts == (0, 0, 0) ? WorktreeState.Clean : WorktreeState.Changed;
            return new(info with { State = state, Note = null }, counts.Staged, counts.Unstaged, counts.Untracked);
        }
        catch (Exception ex) when (Unavailable(ex)) { return Unknown(); }

        WorktreeAudit Unknown() => new(info with
        {
            State = WorktreeState.Unknown,
            Note = "Incomplete, changing or unsupported data. Local changes cannot be ruled out."
        }, null, null, null);
    }

    private (int Staged, int Unstaged, int Untracked) Examine(Entry entry)
    {
        var data = entry.Data;
        ApplyRemainingBudget(data);
        var catalog = entry.Catalog;
        var scope = new FileAccessPolicy(entry.Info.Path!, _excluded);
        var nested = _entries.Where(e => e != entry && scope.Includes(e.Info.Path!))
            .Select(e => scope.Relative(e.Info.Path!)).ToArray();
        var index = catalog.Index();
        var commit = catalog.Committed(_ => true);
        var paths = commit.Keys.Union(index.Keys, StringComparer.Ordinal).ToArray();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int staged = 0, unstaged = 0, untracked = 0;
        var files = new Dictionary<string, FileAccessPolicy.FileStamp?>(StringComparer.Ordinal);
        var directories = new List<(string Path, FileAccessPolicy.FileStamp Stamp, string[] Children)>();

        foreach (var path in paths)
        {
            Token.ThrowIfCancellationRequested();
            ValidateGitPath(path);
            Require(unique.Add(path.Normalize()) && !nested.Any(p => path.Equals(p, Comparison) || path.StartsWith(p + "/", Comparison)));
            commit.TryGetValue(path, out var before);
            index.TryGetValue(path, out var after);
            Require(before is not { Regular: false } && after is not { Regular: false });
            if (before != after) staged++;
            if (before != null) catalog.Blob(before);
            if (after == null) continue;
            if (before != after) catalog.Blob(after);

            // Never open a tracked path through a nested repository that appeared after indexing.
            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            {
                string parent = scope.Resolve(path[..i]);
                _pins.Absent(Path.Join(parent, ".git"));
            }
            string full = scope.Resolve(path);
            if (!LibraryIdentity.Exists(full))
            {
                files.Add(path, null);
                unstaged++;
                continue;
            }
            files.Add(path, FileAccessPolicy.Stamp(full));
            var body = data.Read(scope, path, BlobLimit, out bool executable);
            if (Convert.ToHexStringLower(data.Hash("blob", body)) != after.Id ||
                catalog.FileMode && executable != (after.Mode == "100755")) unstaged++;
        }

        var ignore = new GitIgnore(catalog.IgnoreCase);
        ignore.Add(data, Common, "", "info/exclude");
        Visit("", 0);
        foreach (var (path, stamp) in files)
        {
            Token.ThrowIfCancellationRequested();
            string full = scope.Resolve(path);
            Require(stamp == (LibraryIdentity.Exists(full) ? FileAccessPolicy.Stamp(full) : null));
        }
        foreach (var directory in directories)
        {
            Require(FileAccessPolicy.Stamp(scope.Resolve(directory.Path), directory: true) == directory.Stamp &&
                directory.Children.SequenceEqual(data.Entries(scope, directory.Path)));
        }
        data.Recheck();
        return (staged, unstaged, untracked);

        void Visit(string prefix, int depth)
        {
            Require(depth < 64);
            string relative = prefix.Length == 0 ? "." : prefix[..^1];
            var stamp = FileAccessPolicy.Stamp(scope.Resolve(relative), directory: true);
            var children = data.Entries(scope, relative);
            Require(prefix.Length == 0 || !children.Contains(".git", StringComparer.OrdinalIgnoreCase));
            Require(!children.Contains(".gitattributes", StringComparer.OrdinalIgnoreCase));
            directories.Add((relative, stamp, children));
            int rules = ignore.Count;
            ignore.Add(data, scope, prefix, prefix + ".gitignore");
            foreach (string name in children)
            {
                Token.ThrowIfCancellationRequested();
                if (prefix.Length == 0 && name == ".git") continue;
                string path = prefix + name;
                if (nested.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    if (!ignore.Excluded(path, true)) untracked++;
                    continue;
                }
                ValidateGitPath(path);
                if (index.ContainsKey(path)) continue;
                var attributes = Attributes(scope, path) ?? throw new InvalidDataException();
                bool directory = attributes.HasFlag(FileAttributes.Directory);
                if (ignore.Excluded(path, directory)) continue;
                if (directory) Visit(path + "/", depth + 1);
                else
                {
                    untracked++;
                    files.Add(path, FileAccessPolicy.Stamp(scope.Resolve(path)));
                }
            }
            ignore.Pop(rules);
        }
    }

    internal void ValidateGitPath(string path)
    {
        Require(path.Length is > 0 and <= 4096 && !path.Contains('\\') && !path.Contains(':') && Safe(path));
        var parts = path.Split('/');
        Require(parts.Length <= 64 && parts.All(p => p is not ("" or "." or "..") && p.Length <= 255 &&
            !FileAccessPolicy.IsRestricted(p) && !GitInspection.PrivateName(p) &&
            (!OperatingSystem.IsWindows() || !p.Contains('~')) && !SqlitePreview.IsDatabase(p) && !SqlitePreview.IsSidecar(p)));
        Require(!parts.Contains(".gitattributes", StringComparer.OrdinalIgnoreCase));
    }
}
