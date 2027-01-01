using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Hermes.LocalModels;

internal static partial class LocalFiles
{
    internal static void RequireOwner(SafeFileHandle handle, string? pinnedDirectory = null)
    {
        if (OperatingSystem.IsWindows())
        {
            if (OwnedWindows(handle, pinnedDirectory)) return;
        }
        else if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && OwnedUnix(handle, EffectiveUser())) return;
        throw new UnauthorizedAccessException("Use a private model folder and file owned by the current user.");
    }

    internal static bool OwnedUnix(SafeFileHandle handle, uint user)
    {
        bool held = false;
        try
        {
            handle.DangerousAddRef(ref held);
            int fd = handle.DangerousGetHandle().ToInt32();
            if (OperatingSystem.IsLinux())
            {
                const uint uid = 8;
                return StatX(fd, "", 0x1000, uid, out var info) == 0 &&
                    (info.Mask & uid) != 0 && info.Owner == user;
            }
            if (!OperatingSystem.IsMacOS()) return false;
            int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinFStat64(fd, out var mac) : DarwinFStat(fd, out mac);
            return result == 0 && mac.Owner == user;
        }
        finally { if (held) handle.DangerousRelease(); }
    }

    [SupportedOSPlatform("windows")]
    private static bool OwnedWindows(SafeFileHandle handle, string? pinnedDirectory)
    {
        // A pinned directory was opened for identity only. Request READ_CONTROL
        // separately and match that handle to the non-deletable pin before use.
        using var directory = pinnedDirectory == null ? null :
            CreateFileW(@"\\?\" + pinnedDirectory, 0x20080, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
        if (directory != null && (directory.IsInvalid ||
            !GetFileInformationByHandle(handle, out var first) || !GetFileInformationByHandle(directory, out var second) ||
            first.Volume != second.Volume || first.IndexLow != second.IndexLow || first.IndexHigh != second.IndexHigh ||
            (second.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory))
            return false;
        if (GetSecurityInfo(directory ?? handle, 1, 1, out var owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor) != 0)
            return false;
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            return owner != IntPtr.Zero && user.User is { } sid && new SecurityIdentifier(owner).Equals(sid);
        }
        finally { if (descriptor != IntPtr.Zero) LocalFree(descriptor); }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    [DllImport("advapi32", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle file, uint type, uint fields, out IntPtr owner,
        IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
