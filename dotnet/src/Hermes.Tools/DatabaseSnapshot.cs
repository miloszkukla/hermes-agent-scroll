using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    private const string Unavailable = "SQLite preview requires a closed standalone file without links, journals, WAL or shared memory.";

    // Never open the workspace path as a SQLite connection. Apply the same descriptor guard
    // to other file tools before they try to decode database bytes as text.
    private byte[] ReadDatabase(string path, int maxBytes)
    {
        CheckSidecars(path);
        var modified = File.GetLastWriteTimeUtc(path);
        using var handle = OpenSnapshot(path);
        using var file = new FileStream(handle, FileAccess.Read);
        var bytes = ReadContents(file, maxBytes);
        Resolve(path);
        CheckSidecars(path);
        if (modified != File.GetLastWriteTimeUtc(path) || file.Length != bytes.Length)
            throw new IOException(Unavailable);
        // The Windows handle denies competing opens, writes and renames for the entire read.
        if (OperatingSystem.IsWindows()) return bytes;
        if (Identity(path, -1) is not { } current || current != Identity(null, (int)handle.DangerousGetHandle()))
            throw new IOException(Unavailable);
        var header = new byte[Math.Min(bytes.Length, 100)];
        // A SafeFileHandle constructed from a Unix descriptor can use sequential reads even
        // through RandomAccess. pread checks the header without moving the open file offset.
        var read = ReadAt(handle, header, (nuint)header.Length, 0);
        if (read != header.Length || !bytes.AsSpan().StartsWith(header))
            throw new IOException(Unavailable);
        return bytes;
    }

    private void CheckSidecars(string path)
    {
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
        {
            try { File.GetAttributes(Resolve(path + suffix)); }
            catch (FileNotFoundException) { continue; }
            throw new IOException(Unavailable);
        }
    }

    private static SafeFileHandle OpenSnapshot(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = WindowsFile(path, metadataOnly: false);
            if (IsRegularWindowsFile(handle))
                return handle;
            handle.Dispose();
            throw new IOException(Unavailable);
        }
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException(Unavailable);

        // Closing even a second, read-only descriptor can release another connection's POSIX locks.
        // Compare file identities without opening the candidate or following descriptor symlinks.
        var expected = Identity(path, -1) ?? throw new IOException(Unavailable);
        var directory = OperatingSystem.IsLinux() ? "/proc/self/fd" : "/dev/fd";
        var entries = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (++entries > 16_384 || !int.TryParse(Path.GetFileName(entry), out var fd) || Identity(null, fd) == expected)
                throw new IOException(Unavailable);
        }

        // O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC. Recheck the opened descriptor itself.
        var flags = OperatingSystem.IsLinux() ? LinuxNoFollow(RuntimeInformation.ProcessArchitecture) | 0x800 | 0x80000 : 0x100 | 4 | 0x1000000;
        var descriptor = OpenReadOnly(path, flags);
        if (descriptor < 0)
            throw new IOException(Unavailable);
        var result = new SafeFileHandle(descriptor, ownsHandle: true);
        if (Identity(null, descriptor) == expected)
            return result;
        result.Dispose();
        throw new IOException(Unavailable);
    }

    internal static int LinuxNoFollow(Architecture architecture) => architecture switch
    {
        Architecture.Arm64 or Architecture.Arm => 0x8000,
        Architecture.X64 or Architecture.X86 => 0x20000,
        _ => throw new PlatformNotSupportedException(Unavailable)
    };

    private static (ulong Device, ulong Inode)? Identity(string? path, int descriptor)
    {
        if (OperatingSystem.IsLinux())
        {
            const int AtCurrentDirectory = -100, EmptyPath = 0x1000, NoFollow = 0x100, TypeLinksAndInode = 0x105;
            if (LinuxStatX(path == null ? descriptor : AtCurrentDirectory, path ?? "", path == null ? EmptyPath : NoFollow,
                    TypeLinksAndInode, out var info) != 0 || info.Links != 1 || (info.Mode & 0xF000) != 0x8000)
                return null;
            return (((ulong)info.Major << 32) | info.Minor, info.Inode);
        }
        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        var status = path == null
            ? x64 ? DarwinFStat64(descriptor, out var mac) : DarwinFStat(descriptor, out mac)
            : x64 ? DarwinStat64(path, out mac) : DarwinStat(path, out mac);
        return status == 0 && mac.Links == 1 && (mac.Mode & 0xF000) == 0x8000 ? (mac.Device, mac.Inode) : null;
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenReadOnly(string path, int flags);

    [DllImport("libc", EntryPoint = "pread")]
    private static extern nint ReadAt(SafeFileHandle file, [Out] byte[] buffer, nuint count, long offset);

    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int DarwinFStat64(int fd, out MacStat stat);

    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int DarwinFStat(int fd, out MacStat stat);
}
