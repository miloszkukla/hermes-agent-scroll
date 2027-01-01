using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    internal static SafeFileHandle PinGitPointer(string path, FileStamp expected)
    {
        var handle = OperatingSystem.IsWindows() ? WindowsFile(path, metadataOnly: true) : OpenGitPath(path);
        try
        {
            CheckPlanHandle(handle, expected);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static byte[] ReadGitPointer(string path, SafeFileHandle pin, FileStamp expected)
    {
        GitSource.Require(Stamp(path) == expected);
        CheckPlanHandle(pin, expected);
        using var reader = OperatingSystem.IsWindows() ? WindowsFile(path, metadataOnly: false) : null;
        var handle = reader ?? pin;
        CheckPlanHandle(handle, expected);
        long length = RandomAccess.GetLength(handle);
        GitSource.Require(length is > 0 and <= 8192);
        var bytes = new byte[checked((int)length)];
        long count = OperatingSystem.IsWindows()
            ? RandomAccess.Read(handle, bytes, 0)
            : ReadAt(handle, bytes, (nuint)length, 0);
        GitSource.Require(count == length && RandomAccess.GetLength(handle) == length && Stamp(path) == expected);
        return bytes;
    }

    // Do not open a different file if a directory or link changes between validation and open.
    internal FileStream OpenGitFile(string relative, out FileStamp stamp)
    {
        var path = Resolve(relative);
        stamp = Stamp(path);
        if (stamp.Device != Stamp(Root, directory: true).Device)
            throw new IOException("Nested volumes are unavailable.");
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
        {
            handle = WindowsFile(path, metadataOnly: false);
            if (!IsRegularWindowsFile(handle) || !GetFileInformationByHandle(handle, out var info) ||
                info.Volume != stamp.Device || (((ulong)info.IndexHigh << 32) | info.IndexLow) != stamp.Number)
            {
                handle.Dispose();
                throw new IOException("The file changed.");
            }
        }
        else
        {
            handle = OpenGitPath(path);
            if (Identity(null, (int)handle.DangerousGetHandle()) != (stamp.Device, stamp.Number))
            {
                handle.Dispose();
                throw new IOException("The file changed.");
            }
        }
        try
        {
            if (Stamp(Resolve(relative)) != stamp)
                throw new IOException("The file changed.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenGitPath(string path)
    {
        var linux = OperatingSystem.IsLinux();
        if (!linux && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException();
        var architecture = RuntimeInformation.ProcessArchitecture;
        var noFollow = linux ? LinuxNoFollow(architecture) : 0x100;
        var directory = linux ? architecture is Architecture.Arm or Architecture.Arm64 ? 0x4000 : 0x10000 : 0x100000;
        var common = noFollow | (linux ? 0x80000 : 0x1000000); // close-on-exec
        var folderFlags = directory | common | (linux ? 0x200000 : 4); // O_PATH on Linux
        var fileFlags = common | (linux ? 0x800 | 0x100 : 4 | 0x20000); // non-blocking, no controlling terminal
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parent = OpenReadOnly("/", folderFlags);
        if (parent < 0)
            throw new IOException("Cannot verify the workspace.");
        using var root = new SafeFileHandle(parent, ownsHandle: true);
        SafeFileHandle? last = null;
        try
        {
            for (var i = 0; i < parts.Length; ++i)
            {
                var final = i == parts.Length - 1;
                var descriptor = GitOpenAt(last ?? root, parts[i], final ? fileFlags : folderFlags);
                if (descriptor < 0)
                    throw new IOException("Cannot verify the selected file.");
                var next = new SafeFileHandle(descriptor, ownsHandle: true);
                if (final)
                    return next;
                last?.Dispose();
                last = next;
            }
            throw new IOException("No file selected.");
        }
        finally { last?.Dispose(); }
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern int GitOpenAt(SafeFileHandle directory, string child, int flags);
}
