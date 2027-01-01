using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    internal static SafeFileHandle PinInstructions(string path, FileStamp expected)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
            handle = WindowsFile(path, metadataOnly: true);
        else
        {
            // O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC. The prior stamp already excluded special files.
            int flags = OperatingSystem.IsLinux()
                ? LinuxNoFollow(RuntimeInformation.ProcessArchitecture) | 0x800 | 0x80000
                : 0x100 | 4 | 0x1000000;
            handle = new SafeFileHandle(OpenReadOnly(path, flags), ownsHandle: true);
        }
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

    internal static byte[] ReadInstructions(string path, SafeFileHandle pin, FileStamp expected) =>
        ReadPinned(path, pin, expected, AgentsFile.MaxBytes,
            "AGENTS.md must fit in 64 KiB for complete review.", "AGENTS.md changed while it was being read.");

    internal static byte[] ReadPinned(string path, SafeFileHandle pin, FileStamp expected, int maxBytes) =>
        ReadPinned(path, pin, expected, maxBytes,
            "The library file exceeds the review limit.", "The library file changed while it was being read.");

    private static byte[] ReadPinned(string path, SafeFileHandle pin, FileStamp expected, int maxBytes,
        string oversized, string changed)
    {
        // Keep only a metadata handle open across ReplaceFile on Windows. Hold the Unix
        // descriptor across review and always read from offset zero, independent of its cursor.
        CheckPlanHandle(pin, expected);
        using var reader = OperatingSystem.IsWindows() ? WindowsFile(path, metadataOnly: false) : null;
        var handle = reader ?? pin;
        CheckPlanHandle(handle, expected);
        long length = RandomAccess.GetLength(handle);
        if (length < 0 || length > maxBytes)
            throw new InvalidDataException(oversized);
        var bytes = new byte[checked((int)length)];
        long count = OperatingSystem.IsWindows()
            ? RandomAccess.Read(handle, bytes, 0)
            : ReadAt(handle, bytes, (nuint)length, 0);
        if (count != length || RandomAccess.GetLength(handle) != length || Stamp(path) != expected)
            throw new IOException(changed);
        return bytes;
    }

    internal static SafeFileHandle PreventInstructionsFolderMove(string path, FileStamp expected)
    {
        // Unix publication uses the reviewed directory descriptor. Windows takes an explicit
        // non-delete share on each directory for the short, synchronous publication interval.
        if (path.Length >= 248) path = @"\\?\" + path;
        const uint OpenReparsePointAndBackupSemantics = 0x02200000;
        var handle = CreateFileW(path, 0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open,
            OpenReparsePointAndBackupSemantics, IntPtr.Zero);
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

    internal static void PublishUnixInstructions(SafeFileHandle folder, string source, bool exchange)
    {
        // Preserve the displaced inode under the private staging name until both sides pass
        // verification. There is deliberately no overwrite fallback on unsupported filesystems.
        int result;
        try
        {
            const uint Exchange = 2, LinuxNoReplace = 1, DarwinExclusive = 4;
            result = OperatingSystem.IsLinux()
                ? LinuxRenameAt(folder, source, folder, "AGENTS.md", exchange ? Exchange : LinuxNoReplace)
                : DarwinRenameAt(folder, source, folder, "AGENTS.md", exchange ? Exchange : DarwinExclusive);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("Safe publication of AGENTS.md is unavailable.", ex);
        }
        if (result != 0)
            throw new IOException("Cannot safely publish AGENTS.md. Check the file, permissions and filesystem support.");
    }

    [DllImport("libc", EntryPoint = "renameat2")]
    private static extern int LinuxRenameAt(SafeFileHandle source, string oldName, SafeFileHandle target, string name, uint flags);

    [DllImport("libc", EntryPoint = "renameatx_np")]
    private static extern int DarwinRenameAt(SafeFileHandle source, string oldName, SafeFileHandle target, string name, uint flags);
}
