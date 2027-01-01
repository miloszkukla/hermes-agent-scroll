using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.LocalModels;

internal static partial class LocalFiles
{
    internal static (int Directory, int NoFollow) LinuxFlags(Architecture architecture) => architecture switch
    {
        Architecture.Arm64 => (0x4000, 0x8000),
        Architecture.X64 => (0x10000, 0x20000),
        _ => throw new PlatformNotSupportedException("Local models require x64 or arm64.")
    };

    private static SafeFileHandle OpenUnix(string path, bool executable)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Local models require Linux, macOS or Windows.");
        var linux = OperatingSystem.IsLinux();
        var (directory, noFollow) = linux ? LinuxFlags(RuntimeInformation.ProcessArchitecture) : (0x100000, 0x100);
        var closeOnExec = linux ? 0x80000 : 0x1000000;
        var nonBlocking = linux ? 0x800 : 4;
        var noControllingTerminal = linux ? 0x100 : 0x20000;
        var folderFlags = directory | noFollow | closeOnExec | (linux ? 0x200000 : nonBlocking); // O_PATH on Linux
        var parts = path[1..].Split('/');

        // Walk from the filesystem root one component at a time. Relative openat calls keep
        // using the checked parent even when a sibling process renames a directory.
        var parent = OpenAt(linux ? -100 : -2, "/", folderFlags);
        try
        {
            for (var index = 0; index < parts.Length - 1; index++)
            {
                var next = OpenAt((int)parent.DangerousGetHandle(), parts[index], folderFlags);
                parent.Dispose();
                parent = next;
            }

            var descriptor = (int)parent.DangerousGetHandle();
            var name = parts[^1];
            // Inspect the entry before any content open. In particular, never wait on a FIFO.
            var expected = UnixIdentity(descriptor, name);
            if (executable)
            {
                const int execute = 0x49, unsafeMode = 0xC12; // set-id or group/other writable
                if ((expected.Mode & execute) == 0 || (expected.Mode & unsafeMode) != 0 ||
                    AccessAt(descriptor, name, 1, linux ? 0x300 : 0x30) != 0)
                    throw new UnauthorizedAccessException("Choose an executable without set-ID or group or public write permissions.");
            }
            var file = OpenAt(descriptor, name, noFollow | nonBlocking | closeOnExec | noControllingTerminal);
            try
            {
                if (InspectUnix(file) != expected) throw new IOException(Changed);
                return file;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        finally { parent.Dispose(); }
    }

    private static SafeFileHandle OpenAt(int directory, string path, int flags)
    {
        var descriptor = NativeOpenAt(directory, path, flags);
        if (descriptor < 0) throw new IOException(Invalid);
        return new SafeFileHandle(descriptor, ownsHandle: true);
    }

    // Only the operation's unnamed Linux scratch handles have zero links and no access bits.
    // The ordinary file and path checks always require a nonempty, singly linked regular file.
    internal static Identity InspectAnonymous(SafeFileHandle file) => OperatingSystem.IsLinux()
        ? InspectUnix(file, anonymous: true)
        : throw new PlatformNotSupportedException();

    private static Identity InspectUnix(SafeFileHandle file, bool anonymous = false)
    {
        var held = false;
        try
        {
            file.DangerousAddRef(ref held);
            return UnixIdentity((int)file.DangerousGetHandle(), null, anonymous);
        }
        finally
        {
            if (held) file.DangerousRelease();
        }
    }

    private static Identity UnixIdentity(int descriptor, string? name, bool anonymous = false)
    {
        if (OperatingSystem.IsLinux())
        {
            const int EmptyPath = 0x1000, NoFollow = 0x100, NoAutomount = 0x800;
            const uint fields = 0x3C7; // type, mode, link count, mtime, ctime, inode, size
            if (StatX(descriptor, name ?? "", name == null ? EmptyPath : NoFollow | NoAutomount, fields, out var info) != 0 ||
                (info.Mask & fields) != fields || (info.Mode & 0xF000) != 0x8000 ||
                (anonymous ? info.Links != 0 || (info.Mode & 0x0FFF) != 0 || info.Size < 0 : info.Links != 1 || info.Size <= 0))
                throw new IOException(Invalid);
            return new(((ulong)info.Major << 32) | info.Minor, info.Inode, 0, info.Size, info.Modified,
                info.ModifiedNanos, info.ChangedAt, info.ChangedNanos, info.Mode);
        }
        const int noFollow = 0x20;
        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        var status = name == null
            ? x64 ? DarwinFStat64(descriptor, out var mac) : DarwinFStat(descriptor, out mac)
            : x64 ? DarwinStatAt64(descriptor, name, out mac, noFollow) : DarwinStatAt(descriptor, name, out mac, noFollow);
        if (status != 0 || (mac.Mode & 0xF000) != 0x8000 || mac.Links != 1 || mac.Size <= 0)
            throw new IOException(Invalid);
        return new(mac.Device, mac.Inode, 0, mac.Size, mac.Modified, mac.ModifiedNanos, mac.ChangedAt, mac.ChangedNanos, mac.Mode);
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint Owner;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal long Size;
        [FieldOffset(96)] internal long ChangedAt;
        [FieldOffset(104)] internal uint ChangedNanos;
        [FieldOffset(112)] internal long Modified;
        [FieldOffset(120)] internal uint ModifiedNanos;
        [FieldOffset(136)] internal uint Major;
        [FieldOffset(140)] internal uint Minor;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] internal uint Device;
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(6)] internal ushort Links;
        [FieldOffset(8)] internal ulong Inode;
        [FieldOffset(16)] internal uint Owner;
        [FieldOffset(48)] internal long Modified;
        [FieldOffset(56)] internal long ModifiedNanos;
        [FieldOffset(64)] internal long ChangedAt;
        [FieldOffset(72)] internal long ChangedNanos;
        [FieldOffset(96)] internal long Size;
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern int NativeOpenAt(int directory, string path, int flags);

    [DllImport("libc", EntryPoint = "faccessat")]
    private static extern int AccessAt(int directory, string path, int mode, int flags);

    [DllImport("libc", EntryPoint = "pread")]
    private static extern nint PRead(SafeFileHandle file, [Out] byte[] buffer, nuint count, long offset);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int StatX(int directory, string path, int flags, uint mask, out LinuxStat stat);

    [DllImport("libc", EntryPoint = "fstatat$INODE64")]
    private static extern int DarwinStatAt64(int directory, string path, out MacStat stat, int flags);

    [DllImport("libc", EntryPoint = "fstatat")]
    private static extern int DarwinStatAt(int directory, string path, out MacStat stat, int flags);

    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int DarwinFStat64(int fd, out MacStat stat);

    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int DarwinFStat(int fd, out MacStat stat);
}
