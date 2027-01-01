using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using FileStamp = Hermes.Tools.FileAccessPolicy.FileStamp;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

internal sealed partial class WorktreeRegistry
{
    internal void Publish(CheckoutPlan plan, Action<string>? checkpoint)
    {
        Check();
        string workParent = Parent(plan.Work), adminParent = Parent(plan.Admin);
        Ensure(adminParent);
        Ensure(workParent);
        string name = plan.Review.Name;
        Vacant(adminParent, name);
        Vacant(workParent, name);
        Authorize();
        using var admin = new WorktreeStage(adminParent, _pins.Bind(adminParent), plan.Stage, name);
        _registrations = [.. (_registrations ?? []).Append(plan.Stage).Order(StringComparer.Ordinal)];
        // Deliberately retain partial state. Never remove a branch, registration, incomplete
        // directory or human modification in response to a failed or cancelled checkout.
        admin.Write("hermes-creation.json", plan.Receipt);
        admin.Write("locked", Utf8.GetBytes("Hermes detached checkout. Keep until explicitly released.\n"));
        admin.Write("HEAD", Utf8.GetBytes(plan.Review.Commit + "\n"));
        admin.Write("commondir", "../..\n"u8.ToArray());
        admin.Write("gitdir", Utf8.GetBytes(Slash(Path.Join(plan.Work, ".git")) + "\n"));
        admin.Write("index", plan.Index);
        checkpoint?.Invoke("receipt");
        Check();

        Authorize();
        using var checkout = new WorktreeStage(workParent, _pins.Bind(workParent), plan.Stage, name);
        checkout.Write(".git", Utf8.GetBytes("gitdir: " + Slash(plan.Admin) + "\n"));
        int count = 0;
        foreach (var file in plan.Files)
        {
            Token.ThrowIfCancellationRequested();
            if (++count % 64 == 0) Authorize();
            checkout.Write(file.Path, file.Bytes, file.Entry.Mode == "100755");
        }
        checkpoint?.Invoke("prepared");
        VerifyBoth();
        admin.Publish(Authorize);
        _registrations = [.. _registrations.Where(n => n != plan.Stage).Append(name).Order(StringComparer.Ordinal)];
        checkpoint?.Invoke("registered");
        VerifyBoth();
        checkout.Publish(Authorize);
        VerifyBoth();

        var data = new GitSource(Common, Token, new FileAccessPolicy(plan.Admin, _excluded));
        var catalog = new GitCatalog(data);
        catalog.VerifyWorktreeCommit();
        var index = catalog.Index();
        Require(catalog.HeadId == plan.Review.Commit && catalog.BranchReference == null && index.Count == plan.Files.Length &&
            plan.Files.All(file => index.GetValueOrDefault(file.Path) == file.Entry));
        data.Recheck();
        Check();

        void Authorize() => plan.Review.Owner.EnsurePublication(Token);

        void Ensure(string folder)
        {
            Check();
            if (_pins.ExpectedAbsent(folder))
            {
                Authorize();
                string parent = Parent(folder);
                WorktreeStage.CreateDirectory(parent, _pins.Bind(parent), folder);
                _pins.Created(folder);
            }
            Require(_pins.Bind(folder).Device == _volume);
        }

        void VerifyBoth()
        {
            Check();
            admin.Verify(Token);
            checkout.Verify(Token);
            // A loose object or pack can disappear without changing HEAD or its ref.
            // Reopen the object store instead of trusting the pre-approval object cache.
            var source = new GitSource(Common, Token);
            var current = new GitCatalog(source);
            Require(current.HeadId == plan.Review.Commit && current.BranchReference == Selected.Catalog.BranchReference);
            var committed = current.Committed(_ => true);
            Require(committed.Count == plan.Files.Length);
            foreach (var file in plan.Files)
                Require(committed.GetValueOrDefault(file.Path) == file.Entry &&
                    current.Blob(file.Entry).AsSpan().SequenceEqual(file.Bytes));
            source.Recheck();
            Check();
        }

        static string Slash(string path) => path.Replace(Path.DirectorySeparatorChar, '/');
    }
}

internal sealed class WorktreeStage : IDisposable
{
    private readonly string _parent;
    private readonly FileStamp _parentStamp;
    private readonly SafeFileHandle _pin;
    private readonly string _target;
    private readonly Dictionary<string, FileStamp> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (FileStamp Stamp, byte[] Body, bool Executable)> _files = new(StringComparer.Ordinal);
    private string _root;

    internal WorktreeStage(string parent, FileStamp expected, string stage, string name)
    {
        _parent = parent;
        _parentStamp = expected;
        _pin = Hold(parent, _parentStamp);
        try
        {
            _root = Path.Join(parent, stage);
            _target = Path.Join(parent, name);
            CheckParent();
            FileAccessPolicy.CreatePlanFolder(_pin, _root);
            _folders[""] = FileAccessPolicy.Stamp(_root, directory: true);
        }
        catch { _pin.Dispose(); throw; }
    }

    private static SafeFileHandle Hold(string directory, FileStamp stamp) => OperatingSystem.IsWindows()
        ? FileAccessPolicy.PreventInstructionsFolderMove(directory, stamp)
        : FileAccessPolicy.HoldPlanFolder(directory, stamp);

    internal static void CreateDirectory(string parent, FileStamp stamp, string destination)
    {
        FileAccessPolicy.RejectLinkedAncestors(parent);
        using var held = Hold(parent, stamp);
        FileAccessPolicy.CreatePlanFolder(held, destination);
        Require(stamp == FileAccessPolicy.Stamp(parent, directory: true));
    }

    private void CheckParent()
    {
        FileAccessPolicy.RejectLinkedAncestors(_parent);
        FileAccessPolicy.CheckPlanHandle(_pin, _parentStamp, directory: true);
        Require(_parentStamp == FileAccessPolicy.Stamp(_parent, directory: true));
        if (_root != _target) Require(!LibraryIdentity.Exists(_target));
    }

    internal void Write(string relative, byte[] body, bool executable = false)
    {
        CheckParent();
        string prefix = "";
        var parts = relative.Split('/');
        foreach (var segment in parts[..^1])
        {
            string key = prefix.Length == 0 ? segment : prefix + "/" + segment;
            string directory = Path.Join(_root, key);
            if (!_folders.ContainsKey(key))
            {
                using var held = Hold(Path.Join(_root, prefix), _folders[prefix]);
                FileAccessPolicy.CreatePlanFolder(held, directory);
                _folders.Add(key, FileAccessPolicy.Stamp(directory, directory: true));
            }
            prefix = key;
        }

        string parent = Path.Join(_root, prefix);
        string path = Path.Join(_root, relative);
        FileAccessPolicy.RejectLinkedAncestors(parent);
        using var folder = Hold(parent, _folders[prefix]);
        FileStamp written;
        using (var handle = FileAccessPolicy.NewWorktreeFile(folder, path, executable))
        {
            RandomAccess.Write(handle, body, 0);
            RandomAccess.FlushToDisk(handle);
            written = FileAccessPolicy.Stamp(path);
            FileAccessPolicy.CheckPlanHandle(handle, written);
        }
        // Windows may finalize the last-write timestamp when the writer closes.
        var stamp = FileAccessPolicy.Stamp(path);
        Require((written.Device, written.Number) == (stamp.Device, stamp.Number));
        _files.Add(relative, (stamp, body, executable));
    }

    internal void Verify(CancellationToken token)
    {
        CheckParent();
        if (_root != _target) WorktreeRegistry.Vacant(_parent, Path.GetFileName(_target), Path.GetFileName(_root));
        foreach (var (name, stamp) in _folders)
        {
            token.ThrowIfCancellationRequested();
            string folder = Path.Join(_root, name);
            FileAccessPolicy.RejectLinkedAncestors(folder);
            Require(FileAccessPolicy.Stamp(folder, directory: true) == stamp);
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                token.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');
                Require(_folders.ContainsKey(relative) || _files.ContainsKey(relative));
            }
        }
        foreach (var (name, expected) in _files)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Join(_root, name);
            using var handle = FileAccessPolicy.PinGitPointer(path, expected.Stamp);
            byte[] body = FileAccessPolicy.ReadPinned(path, handle, expected.Stamp, expected.Body.Length);
            Require(body.AsSpan().SequenceEqual(expected.Body));
            if (!OperatingSystem.IsWindows())
                Require(File.GetUnixFileMode(handle) == FileAccessPolicy.WorktreeFileMode(expected.Executable));
        }
    }

    internal void Publish(Action authorize)
    {
        CheckParent();
        string target = Path.GetFileName(_target);
        WorktreeRegistry.Vacant(_parent, target, Path.GetFileName(_root));
        authorize();
        CheckParent();
        Require(FileAccessPolicy.Stamp(_root, directory: true) == _folders[""]);
        if (OperatingSystem.IsWindows()) Directory.Move(_root, _target);
        else FileAccessPolicy.PublishWorktreeFolder(_pin, Path.GetFileName(_root), target);
        _root = _target;
        Require(FileAccessPolicy.Stamp(_root, directory: true) == _folders[""]);
    }

    public void Dispose() => _pin.Dispose();
}

internal sealed partial class FileAccessPolicy
{
    internal static UnixFileMode WorktreeFileMode(bool executable) =>
        UnixFileMode.UserRead | UnixFileMode.UserWrite | (executable ? UnixFileMode.UserExecute : UnixFileMode.None);

    internal static SafeFileHandle NewWorktreeFile(SafeFileHandle folder, string path, bool executable)
    {
        if (OperatingSystem.IsWindows())
            return File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        int flags = OperatingSystem.IsLinux()
            ? 1 | 0x40 | 0x80 | 0x80000 | LinuxNoFollow(RuntimeInformation.ProcessArchitecture)
            : 1 | 0x200 | 0x800 | 0x1000000 | 0x100;
        string name = Path.GetFileName(path);
        uint mode = (uint)WorktreeFileMode(executable);
        int fd = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? CreateWorktreeFileDarwinArm64(folder, name, flags, 0, 0, 0, 0, 0, mode)
            : CreateWorktreeFile(folder, name, flags, mode);
        if (fd < 0) throw new IOException("Cannot exclusively create the checkout file.");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (File.GetUnixFileMode(handle) != (UnixFileMode)mode)
                throw new IOException("Cannot verify private checkout permissions.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void PublishWorktreeFolder(SafeFileHandle parent, string original, string target)
    {
        int result = OperatingSystem.IsLinux() ? LinuxRenameAt(parent, original, parent, target, 1)
            : OperatingSystem.IsMacOS() ? DarwinRenameAt(parent, original, parent, target, 4) : -1;
        if (result != 0) throw new IOException("Cannot exclusively publish the checkout folder.");
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern int CreateWorktreeFile(SafeFileHandle parent, string name, int flags, uint mode);

    // Darwin arm64 passes openat's variadic mode on the stack, after x0–x7.
    [DllImport("libc", EntryPoint = "openat")]
    private static extern int CreateWorktreeFileDarwinArm64(SafeFileHandle parent, string name, int flags,
        nint x3, nint x4, nint x5, nint x6, nint x7, uint mode);
}
