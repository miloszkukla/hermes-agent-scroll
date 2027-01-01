using Microsoft.Win32.SafeHandles;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;

namespace Hermes.Tools;

/// <summary>Operator-only, create-new publication. Pin the folder chain during review and stage in the final folder.</summary>
internal sealed class ReviewedDestination : IDisposable
{
    private sealed record Folder(string Path, FileStamp Identity, SafeFileHandle Handle);
    private readonly List<Folder> _held = [];
    private readonly string _root;
    private readonly string[] _folders;
    internal string Target { get; }

    private readonly bool _profileExport;

    internal static ReviewedDestination ProfileExport(string home, string name) =>
        new(home, name, ["sessions", "saved"], profileExport: true);

    internal ReviewedDestination(string folder, string name, params string[] subfolders)
        : this(folder, name, subfolders, profileExport: false) { }

    private ReviewedDestination(string folder, string name, string[] subfolders, bool profileExport)
    {
        if (!Path.IsPathFullyQualified(folder) || !Literal(name) || !subfolders.All(Literal) ||
            OperatingSystem.IsWindows() && folder.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Select an unambiguous local destination.");
        _profileExport = profileExport;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string path = _root;
        _folders = new string[subfolders.Length];
        for (int i = 0; i < _folders.Length; i++)
            _folders[i] = path = Path.Combine(path, subfolders[i]);
        Target = Path.Combine(path, name);

        static bool Literal(string part) => !string.IsNullOrWhiteSpace(part) && part is not ("." or "..") &&
            Path.GetFileName(part) == part && !Path.IsPathRooted(part);
    }

    internal void Capture()
    {
        var chain = new Stack<string>();
        for (var entry = new DirectoryInfo(_root); entry != null; entry = entry.Parent)
        {
            if (chain.Count >= 128 || !_profileExport && entry.Parent != null && FileAccessPolicy.IsRestricted(entry.Name))
                throw new UnauthorizedAccessException("Select a folder outside protected directories.");
            chain.Push(entry.FullName);
        }
        foreach (var path in chain) Hold(path);
        foreach (var path in _folders)
        {
            if (Missing(path)) break;
            Hold(path);
        }
        Verify();
    }

    private void Hold(string path)
    {
        var identity = FileAccessPolicy.Stamp(path, directory: true);
        _held.Add(new(path, identity, FileAccessPolicy.HoldPlanFolder(path, identity)));
    }

    private static bool Missing(string path)
    {
        try { File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        return false;
    }

    private void Verify(bool requireVacant = true)
    {
        foreach (var folder in _held)
            if (FileAccessPolicy.Stamp(folder.Path, directory: true) != folder.Identity)
                throw new IOException("The destination folder changed during review.");
        if (!requireVacant) return;
        foreach (var path in _folders)
            if (!_held.Any(f => f.Path == path) && !Missing(path))
                throw new IOException("A destination folder appeared during review. Review it again.");
        if (!Missing(Target)) throw new IOException("Refusing to overwrite an existing file.");
    }

    internal void Publish(byte[] bytes, Action? beforePublish, CancellationToken token, Action<Action>? commit = null)
    {
        Verify();
        int original = _held.Count;
        try
        {
            foreach (string path in _folders)
            {
                if (_held.Any(f => f.Path == path)) continue;
                token.ThrowIfCancellationRequested();
                FileAccessPolicy.CreatePlanFolder(_held[^1].Handle, path);
                Hold(path);
                Verify();
            }
            Write(bytes, beforePublish, token, commit);
        }
        catch
        {
            // Remove only empty, newly created directories that still belong to this operation.
            while (_held.Count > original)
            {
                try
                {
                    Verify(requireVacant: false);
                    var created = _held[^1];
                    Directory.Delete(created.Path, recursive: false);
                    created.Handle.Dispose();
                    _held.RemoveAt(_held.Count - 1);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { break; }
            }
            throw;
        }
    }

    private void Write(byte[] bytes, Action? beforePublish, CancellationToken token, Action<Action>? commit)
    {
        // Keep a handle to the exact staged file through the create-new move. Linux can also
        // anchor the temporary name and cleanup to the held directory if its path is renamed.
        var folder = _held[^1];
        string root = OperatingSystem.IsLinux() ? $"/proc/self/fd/{folder.Handle.DangerousGetHandle()}" : folder.Path;
        string staged = Path.Combine(root, ".hermes-tmp-" + Guid.NewGuid().ToString("N"));
        string final = Path.Combine(root, Path.GetFileName(Target));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Delete };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(staged, options);
        bool moved = false;
        try
        {
            Verify();
            Check(staged);
            token.ThrowIfCancellationRequested();
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            beforePublish?.Invoke();
            token.ThrowIfCancellationRequested();
            if (commit == null) Move();
            else commit(Move);
            Verify(requireVacant: false);
            Check(Target);
            VerifyBytes();
            Check(Target);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            try
            {
                if (!OperatingSystem.IsLinux()) Verify(requireVacant: false);
                string owned = moved ? final : staged;
                // A hand edit after publication belongs to the operator, even on the same inode.
                if (moved) VerifyBytes();
                Check(owned);
                File.Delete(owned);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }

        // The transcript store can guard only this final step under a short writer transaction.
        void Move()
        {
            Verify();
            Check(staged);
            VerifyBytes();
            token.ThrowIfCancellationRequested();
            File.Move(staged, final, overwrite: false);
            moved = true;
        }

        void Check(string path) => FileAccessPolicy.CheckPlanHandle(stream.SafeFileHandle, FileAccessPolicy.Stamp(path));

        void VerifyBytes()
        {
            stream.Position = 0;
            var copy = new byte[bytes.Length];
            stream.ReadExactly(copy);
            if (stream.ReadByte() != -1 || !bytes.AsSpan().SequenceEqual(copy))
                throw new IOException("The staged file no longer matches the approved text.");
        }
    }

    public void Dispose()
    {
        foreach (var folder in _held) folder.Handle.Dispose();
    }
}
