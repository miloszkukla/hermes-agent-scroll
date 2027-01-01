using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    // Zero requested access allows metadata inspection alongside ordinary open files.
    // Open the reparse point itself so a link cannot turn that inspection into a target read.
    private static SafeFileHandle WindowsFile(string path, bool metadataOnly, bool directory = false)
    {
        const uint GenericRead = 0x80000000, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        if (path.Length >= 260 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = Path.GetFullPath(path);
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        }
        return CreateFileW(path, metadataOnly ? 0u : GenericRead,
            metadataOnly ? FileShare.ReadWrite | FileShare.Delete : FileShare.None,
            IntPtr.Zero, FileMode.Open, OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
    }

    private static bool IsRegularWindowsFile(SafeFileHandle handle)
    {
        const FileAttributes rejected = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory;
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out var info) &&
               info.Links == 1 && (info.Attributes & rejected) == 0;
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInfo
    {
        [FieldOffset(0)] internal FileAttributes Attributes;
        [FieldOffset(20)] internal long Modified;
        [FieldOffset(28)] internal uint Volume;
        [FieldOffset(40)] internal uint Links;
        [FieldOffset(44)] internal uint IndexHigh;
        [FieldOffset(48)] internal uint IndexLow;
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare sharing, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileInfo information);
}
