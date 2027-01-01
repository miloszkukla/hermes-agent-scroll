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

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatX
    {
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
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
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInfo
    {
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

    [DllImport("kernel32")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileInfo information);
}
