using System.Runtime.InteropServices;

namespace Hermes.Tools;

internal sealed partial class FileAccessPolicy
{
    // Do not bind a directory to its modification time. Staging a sibling changes that time.
    internal readonly record struct FileStamp(ulong Device, ulong Number, long Modified, long Nanos);

    internal static FileStamp Stamp(string path, bool directory = false)
    {
        var type = directory ? 0x4000 : 0x8000;
        if (OperatingSystem.IsLinux())
        {
            const int AtCurrentDirectory = -100, NoFollow = 0x100;
            const uint TypeLinksInode = 0x105, Modified = 0x40;
            var fields = directory ? TypeLinksInode : TypeLinksInode | Modified;
            if (LinuxStatX(AtCurrentDirectory, path, NoFollow, fields, out var info) == 0 &&
                (info.Mask & fields) == fields && (info.Mode & 0xF000) == type && (directory || info.Links == 1))
                return new(((ulong)info.Major << 32) | info.Minor, info.Inode,
                    directory ? 0 : info.Modified, directory ? 0 : info.ModifiedNanos);
        }
        else if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinStat64(path, out var info) : DarwinStat(path, out info);
            if (result == 0 && (info.Mode & 0xF000) == type && (directory || info.Links == 1))
                return new(info.Device, info.Inode, directory ? 0 : info.Modified, directory ? 0 : info.ModifiedNanos);
        }
        else if (OperatingSystem.IsWindows())
        {
            using var handle = WindowsFile(path, metadataOnly: true, directory);
            if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var info) &&
                (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                info.Attributes.HasFlag(FileAttributes.Directory) == directory && (directory || info.Links == 1))
                return new(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow, directory ? 0 : info.Modified, 0);
        }
        throw new IOException(directory ? "Cannot verify the workspace directory." :
            "Cannot verify the file. A regular file without additional links is required.");
    }
}
