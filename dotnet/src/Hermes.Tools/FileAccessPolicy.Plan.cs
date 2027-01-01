using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    // Keep an open reference across the operator review. Removing and recreating an empty
    // folder can otherwise recycle its inode before the next path check.
    internal static SafeFileHandle HoldPlanFolder(string path, FileStamp expected)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
            handle = WindowsFile(path, metadataOnly: true, directory: true);
        else
        {
            // O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC. O_PATH on Linux needs no read permission.
            var arch = RuntimeInformation.ProcessArchitecture;
            int flags = OperatingSystem.IsLinux()
                ? 0x200000 | 0x80000 | LinuxNoFollow(arch) | (arch is Architecture.Arm64 or Architecture.Arm ? 0x4000 : 0x10000)
                : 0x100000 | 0x100 | 0x1000000;
            handle = new SafeFileHandle(OpenReadOnly(path, flags), ownsHandle: true);
        }
        try
        {
            CheckPlanHandle(handle, expected, directory: true);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void CheckPlanHandle(SafeFileHandle handle, FileStamp expected, bool directory = false)
    {
        if (handle.IsInvalid || handle.IsClosed) throw new IOException("Cannot verify the plan path.");
        if (OperatingSystem.IsWindows())
        {
            if (GetFileInformationByHandle(handle, out var file) &&
                (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                file.Attributes.HasFlag(FileAttributes.Directory) == directory && (directory || file.Links == 1) &&
                file.Volume == expected.Device && ((ulong)file.IndexHigh << 32 | file.IndexLow) == expected.Number)
                return;
        }
        else
        {
            int fd = (int)handle.DangerousGetHandle();
            if (!directory)
            {
                if (Identity(null, fd) == (expected.Device, expected.Number)) return;
            }
            else if (OperatingSystem.IsLinux())
            {
                const int EmptyPath = 0x1000, TypeAndInode = 0x101;
                if (LinuxStatX(fd, "", EmptyPath, TypeAndInode, out var folder) == 0 &&
                    (folder.Mask & TypeAndInode) == TypeAndInode && (folder.Mode & 0xF000) == 0x4000 &&
                    ((ulong)folder.Major << 32 | folder.Minor) == expected.Device && folder.Inode == expected.Number)
                    return;
            }
            else if (OperatingSystem.IsMacOS())
            {
                var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                    ? DarwinFStat64(fd, out var folder) : DarwinFStat(fd, out folder);
                if (result == 0 && (folder.Mode & 0xF000) == 0x4000 && folder.Device == expected.Device &&
                    folder.Inode == expected.Number) return;
            }
        }
        throw new IOException("The plan path changed. Review it again.");
    }

    internal static void CreatePlanFolder(SafeFileHandle parent, string path)
    {
        // Create exactly one absent component. Never recreate the selected project or adopt
        // a directory added by another process while the prompt was open.
        bool created = OperatingSystem.IsWindows()
            ? CreateDirectoryW(path.Length >= 248 ? @"\\?\" + path : path, IntPtr.Zero)
            : MakePlanDirectory(parent, Path.GetFileName(path), 0x1C0) == 0; // 0700
        if (!created) throw new IOException("The plan folder could not be created exclusively.");
    }

    [DllImport("libc", EntryPoint = "mkdirat")]
    private static extern int MakePlanDirectory(SafeFileHandle parent, string name, uint mode);

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
}
