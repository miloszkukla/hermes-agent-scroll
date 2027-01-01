using System.Runtime.InteropServices;
using Hermes.Core;
using Hermes.Tools;
using Microsoft.Win32.SafeHandles;
using static Hermes.Tools.FileAccessPolicy;

namespace Hermes.Application;

internal sealed partial class McpPolicyFile
{
    // All Unix file opens and namespace changes are relative to the original profile
    // descriptor, including cleanup when a directory is renamed during review.
    private SafeFileHandle Folder => _folders[^1].Handle;

    private SafeFileHandle OpenUnix(string name, bool writable = false, bool create = false)
    {
        bool mac = OperatingSystem.IsMacOS();
        var arch = RuntimeInformation.ProcessArchitecture;
        // O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC. Create only with O_CREAT | O_EXCL.
        int flags = mac ? 0x1000104 : ProfileFileLock.LinuxFlags(arch).NoFollow | 0x80800;
        if (writable) flags |= 2;
        if (create) flags |= mac ? 0xa00 : 0xc0;
        const int userOnly = 0x180;
        int fd = create && mac && arch == Architecture.Arm64
            ? CreateAtDarwinArm64(Folder, name, flags, 0, 0, 0, 0, 0, userOnly)
            : OpenAt(Folder, name, flags, userOnly);
        if (fd < 0) throw Changed();
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    private SafeFileHandle Writer(string name, bool create)
    {
        if (!OperatingSystem.IsWindows()) return OpenUnix(name, writable: true, create);
        var path = Path.Join(_home, name);
        if (path.Length >= 260) path = @"\\?\" + path;
        const uint ReadWrite = 0xc0000000, OpenReparsePoint = 0x00200000;
        var handle = CreateFileW(path, ReadWrite, FileShare.None, 0,
            create ? FileMode.CreateNew : FileMode.Open, OpenReparsePoint, 0);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw Changed();
    }

    private FileStream Acquire(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _lifetime.ThrowIfCancellationRequested();
        VerifyFolders();
        string name = Path.GetFileName(path);
        string physical = Path.Join(_home, name);
        FileStamp? existing = LibraryIdentity.Exists(physical) ? Stamp(physical) : null;
        var handle = Writer(name, create: existing == null);
        try
        {
            // Profile.LockSettings uses FileShare.None, implemented with flock on Unix.
            const int ExclusiveNonblocking = 2 | 4;
            if (!OperatingSystem.IsWindows() && Flock(handle, ExclusiveNonblocking) != 0) throw Changed();
            if (existing.HasValue) CheckPlanHandle(handle, existing.Value);
            CheckPlanHandle(handle, Stamp(physical));
            return new FileStream(handle, FileAccess.ReadWrite);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void Exchange(string name)
    {
        const uint Swap = 2; // Linux RENAME_EXCHANGE or Darwin RENAME_SWAP.
        int result = OperatingSystem.IsLinux()
            ? LinuxRenameAt(Folder, name, Folder, PolicyName, Swap)
            : DarwinRenameAt(Folder, name, Folder, PolicyName, Swap);
        if (result != 0) throw Changed();
    }

    private void Remove(string name, FileStamp expected)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Join(_home, name);
            using var pin = PinInstructions(path, expected);
            File.Delete(path);
        }
        else
        {
            using var pin = OpenUnix(name);
            CheckPlanHandle(pin, expected);
            if (UnlinkAt(Folder, name, 0) != 0) throw Changed();
        }
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern int OpenAt(SafeFileHandle folder, string name, int flags, int mode);

    // Darwin arm64 passes openat's variadic mode on the stack, after x0–x7.
    [DllImport("libc", EntryPoint = "openat")]
    private static extern int CreateAtDarwinArm64(SafeFileHandle folder, string name, int flags,
        nint x3, nint x4, nint x5, nint x6, nint x7, int mode);

    [DllImport("libc", EntryPoint = "flock")]
    private static extern int Flock(SafeFileHandle descriptor, int operation);

    [DllImport("libc", EntryPoint = "unlinkat")]
    private static extern int UnlinkAt(SafeFileHandle folder, string name, int flags);

    [DllImport("libc", EntryPoint = "renameat2")]
    private static extern int LinuxRenameAt(SafeFileHandle source, string oldName, SafeFileHandle target, string name, uint flags);

    [DllImport("libc", EntryPoint = "renameatx_np")]
    private static extern int DarwinRenameAt(SafeFileHandle source, string oldName, SafeFileHandle target, string name, uint flags);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode disposition, uint flags, nint template);
}
