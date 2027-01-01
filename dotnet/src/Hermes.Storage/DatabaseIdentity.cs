using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Storage;

/// <summary>Physical identity, independent of file contents, timestamps and SQLite page revisions.</summary>
internal readonly record struct DatabaseIdentity(ulong Device, ulong FileId)
{
    internal static DatabaseIdentity? Read(string path)
    {
        // Do not open and close a second descriptor on Unix. Closing it can
        // release process-wide SQLite locks held by an existing connection.
        if (OperatingSystem.IsLinux())
        {
            const int AtCurrentDirectory = -100, NoFollow = 0x100, TypeLinksAndInode = 0x105;
            if (LinuxStat(AtCurrentDirectory, path, NoFollow, TypeLinksAndInode, out var info) != 0 ||
                (info.Mode & 0xF000) != 0x8000 || info.Links != 1)
                return null;
            return new(((ulong)info.Major << 32) | info.Minor, info.Inode);
        }
        if (OperatingSystem.IsMacOS())
        {
            int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinStat64(path, out var info) : DarwinStat(path, out info);
            if (result != 0 || (info.Mode & 0xF000) != 0x8000 || info.Links != 1)
                return null;
            return new(info.Device, info.Inode);
        }
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The native conversation store requires Windows, Linux or macOS.");
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0)
                return null;
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1)
                return null;
            return new(info.Volume, ((ulong)info.High << 32) | info.Low);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool Private(ushort mode, uint user, uint links) =>
        mode == 0x8180 && user == EffectiveUser() && links == 1;

    // Stat the live database without opening a second Unix descriptor. A database's
    // ordinary change time advances on writes, so never substitute it for birth time.
    internal static (DatabaseIdentity Id, long Birth, long Fraction)? RecoveryIdentity(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            const int AtCurrentDirectory = -100, NoFollow = 0x100;
            if (LinuxStat(AtCurrentDirectory, path, NoFollow, 0xfff, out var info) == 0 &&
                (info.Mask & 0x10f) == 0x10f && Private(info.Mode, info.User, info.Links))
            {
                var id = new DatabaseIdentity(((ulong)info.Major << 32) | info.Minor, info.Inode);
                return (info.Mask & 0x800) != 0 ? (id, info.Birth, info.Nanos) : (id, 0, 0);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinStat64(path, out var info) : DarwinStat(path, out info);
            if (result == 0 && Private(info.Mode, info.User, info.Links))
                return (new(info.Device, info.Inode), info.Birth, info.Nanos);
        }
        else if (OperatingSystem.IsWindows() && Read(path) is { } expected)
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (MarkerIdentity(handle) is { } actual && actual.Id == expected) return actual;
        }
        return null;
    }

    // Lifetime files are opened independently of SQLite. Check the locked descriptor,
    // including its birth timestamp to distinguish a rapidly recycled inode.
    internal static (DatabaseIdentity Id, long Birth, long Fraction)? MarkerIdentity(SafeFileHandle file)
    {
        if (OperatingSystem.IsLinux())
        {
            const int EmptyPath = 0x1000;
            if (LinuxStat(file.DangerousGetHandle().ToInt32(), "", EmptyPath, 0xfff, out var info) == 0 &&
                Private(info.Mode, info.User, info.Links))
            {
                var id = new DatabaseIdentity(((ulong)info.Major << 32) | info.Minor, info.Inode);
                return (info.Mask & 0x800) != 0 ? (id, info.Birth, info.Nanos) : (id, info.Change, info.ChangeNanos);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinFileStat64(file, out var info) : DarwinFileStat(file, out info);
            if (result == 0 && Private(info.Mode, info.User, info.Links))
                return (new(info.Device, info.Inode), info.Birth, info.Nanos);
        }
        else if (OperatingSystem.IsWindows() && GetFileInformationByHandle(file, out var windows) &&
            (windows.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0 &&
            windows.Links == 1)
            return (new(windows.Volume, ((ulong)windows.High << 32) | windows.Low), windows.Created, 0);
        return null;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatX
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint User;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(80)] internal long Birth;
        [FieldOffset(88)] internal uint Nanos;
        [FieldOffset(96)] internal long Change;
        [FieldOffset(104)] internal uint ChangeNanos;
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
        [FieldOffset(16)] internal uint User;
        [FieldOffset(80)] internal long Birth;
        [FieldOffset(88)] internal long Nanos;
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInfo
    {
        [FieldOffset(0)] internal FileAttributes Attributes;
        [FieldOffset(4)] internal long Created;
        [FieldOffset(28)] internal uint Volume;
        [FieldOffset(40)] internal uint Links;
        [FieldOffset(44)] internal uint High;
        [FieldOffset(48)] internal uint Low;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int LinuxStat(int dir, string path, int flags, uint mask, out StatX stat);

    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int DarwinStat64(string path, out MacStat stat);

    [DllImport("libc", EntryPoint = "lstat")]
    private static extern int DarwinStat(string path, out MacStat stat);

    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int DarwinFileStat64(SafeFileHandle file, out MacStat stat);

    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int DarwinFileStat(SafeFileHandle file, out MacStat stat);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    [DllImport("kernel32")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileInfo information);
}
