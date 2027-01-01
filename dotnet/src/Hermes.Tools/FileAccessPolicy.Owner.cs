using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUnixUser();

    internal static bool OwnedByUser(SafeFileHandle handle)
    {
        if (handle.IsClosed || handle.IsInvalid) return false;
        int fd = (int)handle.DangerousGetHandle();
        if (OperatingSystem.IsLinux())
        {
            const int EmptyPath = 0x1000, Owner = 8;
            return LinuxStatX(fd, "", EmptyPath, Owner, out var file) == 0 &&
                (file.Mask & Owner) != 0 && file.Owner == EffectiveUnixUser();
        }
        if (!OperatingSystem.IsMacOS()) return false;
        int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? DarwinFStat64(fd, out var info) : DarwinFStat(fd, out info);
        return result == 0 && info.Owner == EffectiveUnixUser();
    }
}
