using System.Text;
using Hermes.Context;
using Hermes.Core;
using Microsoft.Win32.SafeHandles;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

/// <summary>One verified, reciprocal Git worktree route. Never interpret a free-form external Git directory.</summary>
internal sealed class GitWorktree : IDisposable
{
    private sealed record DirectoryPin(string Path, FileStamp Identity, SafeFileHandle Handle);
    private sealed record Pointer(string Path, FileStamp Identity, SafeFileHandle Handle, byte[] Bytes);

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly List<DirectoryPin> _directories = [];
    private readonly List<Pointer> _pointers = [];
    private readonly FileAccessPolicy _work;
    private readonly string[] _secrets;
    private readonly CancellationToken _token;
    private readonly ulong _volume;
    private bool _approved;

    internal FileAccessPolicy Admin { get; }
    internal FileAccessPolicy Common { get; }
    private ApprovalRequest Review { get; }

    internal GitWorktree(FileAccessPolicy work, string? excluded, string[] secrets, CancellationToken token)
    {
        _work = work;
        _secrets = secrets;
        _token = token;
        try
        {
            ValidatePath(work.Root);
            PinDirectoryChain(work.Root);
            _volume = _directories[^1].Identity.Device;
            string local = Path.Join(work.Root, ".git");
            string pointer = ReadPointer(local);
            const string prefix = "gitdir: ";
            Require(pointer.StartsWith(prefix, StringComparison.Ordinal));
            string admin = ResolveRoute(pointer[prefix.Length..], work.Root);
            var entry = new DirectoryInfo(admin);
            Require(entry.Name.Length is > 0 and <= 255 && !entry.Name.StartsWith('.') &&
                entry.Parent?.Name == "worktrees" && entry.Parent.Parent?.Name == ".git");
            var common = entry.Parent!.Parent!;
            Require(common.Parent?.Parent != null && !work.Includes(common.Parent.FullName));
            Admin = new(admin, excluded);
            Common = new(common.FullName, excluded);
            Require(!Common.Includes(work.Root));
            ValidatePath(admin, common.FullName);
            if (excluded != null)
            {
                var profiles = new FileAccessPolicy(excluded);
                Require(!profiles.Includes(common.FullName) && !profiles.Includes(admin));
            }
            PinDirectoryChain(admin);
            Require(FileAccessPolicy.Stamp(Common.Root, directory: true).Device == _volume &&
                FileAccessPolicy.Stamp(Admin.Root, directory: true).Device == _volume);

            // These are the only external files inspected before consent. Both must point
            // exactly where the canonical layout predicts. Never follow a second Git route.
            string commonPath = ResolveRoute(ReadPointer(Admin.Resolve("commondir")), Admin.Root);
            string backlink = ResolveRoute(ReadPointer(Admin.Resolve("gitdir")), Admin.Root);
            Require(commonPath.Equals(Common.Root, Comparison) && backlink.Equals(local, Comparison));
            Require(FileAccessPolicy.Stamp(commonPath, directory: true) == FileAccessPolicy.Stamp(Common.Root, directory: true) &&
                FileAccessPolicy.Stamp(backlink) == _pointers[0].Identity);
            CheckRoute();
            Review = new("inspect_worktree", "Read shared Git metadata for this preview?",
                $"Selected worktree\n{work.Root}\n\nWorktree metadata\n{Admin.Root}\n\nShared Git metadata\n{Common.Root}\n\n" +
                "Read this checkout's HEAD and index, repository settings, exclude rules, branch references and stored Git objects. " +
                "The preview stays local. No sibling checkout files, hooks or external helpers will be used.");
        }
        catch (ArgumentException)
        {
            Dispose();
            throw new InvalidDataException("Invalid Git worktree route.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void ValidatePath(string path, string? common = null)
    {
        Require(path.Length <= 4096 && !path.Any(GitInspection.Hidden) && !path.Contains('\uFFFD') &&
            SecretRedactor.Redact(path, _secrets) == path);
        if (OperatingSystem.IsWindows())
            Require(!path.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(path).DriveType == DriveType.Fixed);
        for (var entry = new DirectoryInfo(path); entry.Parent != null; entry = entry.Parent)
        {
            if (entry.FullName == common) continue;
            var name = entry.Name;
            Require(!FileAccessPolicy.IsRestricted(name) && !GitInspection.PrivateName(name) &&
                (!OperatingSystem.IsWindows() || !name.Contains('~')));
        }
    }

    internal static string ResolveRoute(string value, string relativeTo)
    {
        Require(value.Length is > 0 and <= 4096 && value.Trim() == value && !value.Any(GitInspection.Hidden) &&
            !value.Contains('\uFFFD') && !value.StartsWith("//", StringComparison.Ordinal));
        if (OperatingSystem.IsWindows()) value = value.Replace('/', '\\');
        else Require(!value.Contains('\\'));
        Require(!value.StartsWith(@"\\", StringComparison.Ordinal));
        bool absolute = Path.IsPathFullyQualified(value);
        Require(absolute || !Path.IsPathRooted(value));
        string root = Path.GetPathRoot(value) ?? "";
        bool ascending = !absolute;
        string path = absolute ? root : relativeTo;
        foreach (var part in value[root.Length..].Split(Path.DirectorySeparatorChar))
        {
            Require(part.Length is > 0 and <= 255 && !part.Contains(':'));
            if (part is ".." or ".")
            {
                // Relative links from git worktree --relative-paths may ascend first. A
                // downward step followed by '..' could hide an intermediate symlink.
                Require(ascending);
                if (part == "..") path = Path.GetDirectoryName(path) ?? throw new InvalidDataException();
            }
            else
            {
                ascending = false;
                path = Path.Join(path, part);
            }
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private void PinDirectoryChain(string path)
    {
        var stack = new Stack<string>();
        for (var entry = new DirectoryInfo(path); entry != null; entry = entry.Parent)
        {
            Require(stack.Count < 128);
            stack.Push(entry.FullName);
        }
        foreach (var folder in stack)
        {
            _token.ThrowIfCancellationRequested();
            if (_directories.Any(d => d.Path == folder)) continue;
            var identity = FileAccessPolicy.Stamp(folder, directory: true);
            _directories.Add(new(folder, identity, FileAccessPolicy.HoldPlanFolder(folder, identity)));
        }
    }

    private string ReadPointer(string path)
    {
        var stamp = FileAccessPolicy.Stamp(path);
        Require(stamp.Device == _volume);
        var pin = FileAccessPolicy.PinGitPointer(path, stamp);
        byte[] bytes;
        try { bytes = FileAccessPolicy.ReadGitPointer(path, pin, stamp); }
        catch { pin.Dispose(); throw; }
        _pointers.Add(new(path, stamp, pin, bytes));
        string text = Utf8.GetString(bytes);
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) text = text[..^2];
        else if (text.EndsWith('\n')) text = text[..^1];
        Require(text.Length > 0 && !text.Any(GitInspection.Hidden));
        return text;
    }

    private void CheckRoute()
    {
        _token.ThrowIfCancellationRequested();
        foreach (var folder in _directories)
            Require(FileAccessPolicy.Stamp(folder.Path, directory: true) == folder.Identity);
        foreach (var route in _pointers)
            Require(FileAccessPolicy.ReadGitPointer(route.Path, route.Handle, route.Identity).AsSpan().SequenceEqual(route.Bytes));
    }

    internal async Task ApproveAsync(ApprovalHandler approve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool agreed = await approve(Review, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!agreed) throw new GitWorktreeDeclinedException();
        _approved = true;
    }

    internal void Verify()
    {
        Require(_approved);
        CheckRoute();
    }

    internal bool OwnPath(string path)
    {
        // A directory that was tracked at HEAD may now be a checkout of a different tree.
        // Never read a sibling worktree through one of its formerly tracked paths.
        for (int slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            var parent = _work.Resolve(path[..slash]);
            try { File.GetAttributes(Path.Join(parent, ".git")); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            return false;
        }
        return true;
    }

    public void Dispose()
    {
        foreach (var file in _pointers) file.Handle.Dispose();
        foreach (var directory in _directories) directory.Handle.Dispose();
    }
}
