using System.Diagnostics;
using System.Text;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Tools;

public enum GitChangeMode { Working, Staged, All }

public sealed class GitWorktreeDeclinedException() : InvalidOperationException("Linked Git metadata review was declined.");

public sealed record GitChangesReport(string Stat, string Diff, IReadOnlyList<string> Untracked, bool Empty, bool Truncated)
{
    public override string ToString() => $"Git changes (empty={Empty}, truncated={Truncated})";
}

/// <summary>Local operator preview. Never launches Git or interprets repository commands.</summary>
public static class GitChanges
{
    public static async Task<GitChangesReport> ReadAsync(string workspace, GitChangeMode mode = GitChangeMode.Working,
        IReadOnlyList<string>? paths = null, bool statOnly = false, string? profileHome = null,
        IReadOnlyList<string>? knownSecrets = null, CancellationToken token = default, ApprovalHandler? approve = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (paths?.Count > 64)
            throw new ArgumentException("Choose up to 64 literal paths.", nameof(paths));
        var selected = paths?.ToArray() ?? [];
        var secrets = knownSecrets?.ToArray() ?? [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var budget = TimeSpan.FromSeconds(15);
        var elapsed = Stopwatch.StartNew();
        limit.CancelAfter(budget);
        try
        {
            using var inspection = await Task.Run(() =>
                new GitInspection(workspace, mode, selected, statOnly, profileHome, secrets, limit.Token, approve != null),
                limit.Token).ConfigureAwait(false);
            if (inspection.Worktree is { } linked)
            {
                // A human review is not part of the bounded Git read.
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                limit.Token.ThrowIfCancellationRequested();
                var remaining = budget - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("The Git preview reached its time limit. Select a smaller set of paths.");
                await linked.ApproveAsync(approve!, token).ConfigureAwait(false);
                limit.CancelAfter(remaining);
            }
            return await Task.Run(() =>
            {
                var result = inspection.Read();
                limit.Token.ThrowIfCancellationRequested();
                return result;
            }, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("The Git preview reached its time limit. Select a smaller set of paths.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                   OverflowException or DecoderFallbackException or NotSupportedException)
        {
            throw new InvalidOperationException("Git metadata is unavailable, unsafe, unsupported or changed during inspection.");
        }
    }
}

internal sealed partial class GitInspection : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly FileAccessPolicy _work;
    private readonly FileAccessPolicy _git;
    private readonly string[] _paths;
    private readonly GitChangeMode _mode;
    private readonly bool _statOnly;
    private readonly string[] _secrets;
    private readonly CancellationToken _token;
    internal GitWorktree? Worktree { get; }

    internal GitInspection(string workspace, GitChangeMode mode, string[] paths, bool statOnly, string? profileHome,
        string[] secrets, CancellationToken token, bool canReview)
    {
        if (!Path.IsPathFullyQualified(workspace) || workspace.StartsWith("//", StringComparison.Ordinal) ||
            workspace.StartsWith(@"\\", StringComparison.Ordinal) || workspace.Any(FileAccessPolicy.UnsafeControl))
            throw new ArgumentException("Choose an absolute local workspace folder.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (root == Path.GetPathRoot(root) || OperatingSystem.IsWindows() &&
            (root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network))
            throw new ArgumentException("Select the local repository root.");
        var profiles = profileHome == null ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileHome)));
        var excluded = string.Equals(Path.GetFileName(profiles), "profiles", StringComparison.OrdinalIgnoreCase) ? profiles : profileHome;
        _work = new(root, excluded);
        _git = new(Path.Join(root, ".git"), excluded);
        _mode = mode;
        _secrets = secrets;
        _statOnly = statOnly;
        _token = token;
        FileAccessPolicy.RejectLinkedAncestors(root);
        _work.Resolve(".");
        _git.Resolve(".");
        _paths = paths.Select(ValidateSelection).Distinct(StringComparer.Ordinal).ToArray();
        if (Directory.Exists(_git.Root))
            GitSource.Require(FileAccessPolicy.Stamp(_work.Root, directory: true).Device ==
                FileAccessPolicy.Stamp(_git.Root, directory: true).Device);
        else
        {
            if (!File.Exists(_git.Root))
                throw new InvalidOperationException("Select a local Git repository or linked worktree root.");
            if (!canReview)
                throw new InvalidOperationException("Linked Git metadata requires an interactive review for this preview.");
            Worktree = new GitWorktree(_work, excluded, secrets, token);
            _git = Worktree.Common;
        }
    }

    public void Dispose() => Worktree?.Dispose();

    private string ValidateSelection(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || Path.IsPathRooted(path) || path.Contains(':'))
            throw new ArgumentException("Use literal paths relative to the workspace.");
        path = path.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        if (path == ".")
            return "";
        if (!Allowed(path))
            throw new ArgumentException("A selected path is protected or invalid.");
        try { _work.Resolve(path); }
        catch (UnauthorizedAccessException) { throw new ArgumentException("A selected path is protected or linked."); }
        return path;
    }

    private bool Allowed(string path)
    {
        if (path.Length is 0 or > 4096 || path.Contains('\\') || path.Contains('\uFFFD') ||
            path.Any(Hidden) || path.Count(c => c == '/') >= 64)
            return false;
        foreach (var part in path.Split('/'))
            if (part is "" or "." or ".." || FileAccessPolicy.IsRestricted(part) || PrivateName(part) ||
                OperatingSystem.IsWindows() && part.Contains('~') || SqlitePreview.IsDatabase(part) || SqlitePreview.IsSidecar(part))
                return false;
        return SecretRedactor.Redact(path, _secrets) == path;
    }

    internal static bool Hidden(char c) => FileAccessPolicy.UnsafeControl(c) ||
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or
            System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator;

    internal static bool PrivateName(string part)
    {
        var name = part.ToLowerInvariant();
        if (name is ".authinfo" or ".htpasswd" or ".password-store" or ".secrets" or "secrets" or
            "tokens" or "passwords" or "kubeconfig" || name.StartsWith(".secrets.", StringComparison.Ordinal))
            return true;
        var suffix = Path.GetExtension(name);
        if (suffix is ".jks" or ".p8" or ".kdbx" or ".keystore" or ".tfstate" or ".ovpn")
            return true;
        return suffix is ".json" or ".toml" or ".yaml" or ".yml" or ".txt" or ".ini" or ".conf" or ".cfg" &&
            Path.GetFileNameWithoutExtension(name) is "credential" or "credentials" or "password" or "passwords" or
                "secret" or "secrets" or "token" or "tokens" or "service-account" or "api-key" or "api-keys";
    }

    private bool Selected(string path, bool directory = false) => _paths.Length == 0 || _paths.Any(p =>
        p.Length == 0 || path == p || path.StartsWith(p + "/", StringComparison.Ordinal) ||
        directory && p.StartsWith(path + "/", StringComparison.Ordinal));

    internal GitChangesReport Read()
    {
        Worktree?.Verify();
        var data = new GitSource(_git, _token, Worktree?.Admin);
        var catalog = new GitCatalog(data);
        var patch = new GitPatch(_statOnly, _secrets, _token);
        var index = catalog.Index();
        var baseline = _mode == GitChangeMode.Working ? index : catalog.Committed(path => Selected(path, directory: true));
        var names = _mode == GitChangeMode.Working ? index.Keys.AsEnumerable() : baseline.Keys.Union(index.Keys, StringComparer.Ordinal);
        foreach (var path in names.Order(StringComparer.Ordinal))
        {
            _token.ThrowIfCancellationRequested();
            if (!Selected(path))
                continue;
            if (patch.Full)
            {
                patch.Omitted = true;
                break;
            }
            baseline.TryGetValue(path, out var before);
            index.TryGetValue(path, out var staged);
            if (_mode == GitChangeMode.Staged && before == staged)
                continue;
            if (!Allowed(path) || before is { Regular: false } || staged is { Regular: false })
            {
                patch.Omitted = true;
                continue;
            }
            try
            {
                if (Worktree != null && !Worktree.OwnPath(path))
                {
                    patch.Omitted = true;
                    continue;
                }
                _work.Resolve(path);
                byte[]? right = null;
                string? mode = null;
                if (staged != null)
                {
                    if (_mode == GitChangeMode.Staged)
                    {
                        mode = staged.Mode;
                        right = catalog.Blob(staged);
                    }
                    else if (GitSource.Attributes(_work, path) is { } attributes && !attributes.HasFlag(FileAttributes.Directory))
                    {
                        right = data.Read(_work, path, GitSource.BlobLimit, out var executable);
                        mode = !catalog.FileMode ? staged.Mode : executable ? "100755" : "100644";
                        if (before != null && mode == before.Mode &&
                            Convert.ToHexStringLower(data.Hash("blob", right)) == before.Id)
                            continue;
                    }
                }
                var left = before == null ? null : catalog.Blob(before);
                patch.Add(path, left, right, before?.Mode, mode, untracked: false);
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                patch.Omitted = true;
            }
        }
        if (_mode != GitChangeMode.Staged)
        {
            patch.Omitted |= catalog.ExternalExcludes || catalog.Filters || patch.Full;
            if (!catalog.ExternalExcludes && !patch.Full)
            {
                var tracked = index.Keys.ToHashSet(catalog.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                ScanUntracked(data, catalog, patch, tracked);
            }
        }
        data.Recheck();
        Worktree?.Verify();
        return patch.Report();
    }

    private static bool Unavailable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException;

    private void ScanUntracked(GitSource data, GitCatalog catalog, GitPatch patch, HashSet<string> tracked)
    {
        var ignore = new GitIgnore(catalog.IgnoreCase);
        var count = 0;
        try
        {
            ignore.Add(data, _git, "", "info/exclude");
            Visit("");
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            patch.Omitted = true;
        }

        void Visit(string prefix)
        {
            var rules = ignore.Count;
            try
            {
                var children = data.Entries(_work, prefix.Length == 0 ? "." : prefix[..^1]);
                if (prefix.Length != 0 && children.Contains(".git", StringComparer.OrdinalIgnoreCase))
                {
                    patch.Omitted = true;
                    return;
                }
                if (children.Contains(".gitattributes", StringComparer.OrdinalIgnoreCase))
                    patch.Omitted = true;
                ignore.Add(data, _work, prefix, prefix + ".gitignore");
                foreach (var name in children)
                {
                    _token.ThrowIfCancellationRequested();
                    var path = prefix + name;
                    if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) || tracked.Contains(path) || !Selected(path, directory: true))
                        continue;
                    if (count >= 50 || patch.Full)
                    {
                        patch.Omitted = true;
                        break;
                    }
                    try
                    {
                        if (!Allowed(path))
                        {
                            if (!ignore.Excluded(path, directory: false))
                                patch.Omitted = true;
                            continue;
                        }
                        var attributes = GitSource.Attributes(_work, path) ?? throw new IOException();
                        var directory = attributes.HasFlag(FileAttributes.Directory);
                        if (ignore.Excluded(path, directory))
                            continue;
                        if (directory)
                        {
                            Visit(path + "/");
                            continue;
                        }
                        if (!Selected(path))
                            continue;
                        var bytes = data.Read(_work, path, GitSource.BlobLimit, out var executable);
                        patch.Add(path, null, bytes, null, catalog.FileMode && executable ? "100755" : "100644", untracked: true);
                        count++;
                    }
                    catch (Exception ex) when (Unavailable(ex)) { patch.Omitted = true; }
                }
            }
            finally { ignore.Pop(rules); }
        }
    }
}
