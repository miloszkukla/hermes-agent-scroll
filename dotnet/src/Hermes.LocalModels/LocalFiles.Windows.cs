using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.LocalModels;

internal static partial class LocalFiles
{
    internal static bool InvalidWindowsName(string part)
    {
        if (part.EndsWith(' ') || part.EndsWith('.') || part.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0)
            return true;
        var name = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
               name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
               "0123456789¹²³".Contains(name[3]);
    }

    private static SafeFileHandle OpenWindows(string path, bool executable)
    {
        const uint read = 0x80000000, execute = 0x20, attributes = 0x80;
        const uint noFollow = 0x00200000, noRecall = 0x00100000, directory = 0x02000000;
        if (GetDriveTypeW(path[..3]) is not (2 or 3 or 5 or 6)) throw new IOException(Invalid);
        var full = @"\\?\" + path;
        var ancestors = new List<SafeFileHandle>();
        try
        {
            // Hold non-deletable handles as the path is walked. Never traverse junctions,
            // cloud placeholders or directory symlinks to reach a selected file.
            for (var index = full.IndexOf('\\', 7); index >= 0; index = full.IndexOf('\\', index + 1))
            {
                var parent = CreateFileW(full[..index], 0, FileShare.Read | FileShare.Write,
                    IntPtr.Zero, FileMode.Open, noFollow | directory, IntPtr.Zero);
                ancestors.Add(parent);
                if (parent.IsInvalid || !GetFileInformationByHandle(parent, out var info) ||
                    (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new IOException(Invalid);
            }

            // Inspect metadata first without requesting content from offline files. Request
            // FILE_EXECUTE as well as read access for the server so its ACL is checked.
            using var metadata = CreateFileW(full, attributes, FileShare.Read, IntPtr.Zero, FileMode.Open, noFollow | noRecall, IntPtr.Zero);
            var expected = InspectWindows(metadata);
            var file = CreateFileW(full, executable ? read | execute : read, FileShare.Read,
                IntPtr.Zero, FileMode.Open, noFollow | noRecall, IntPtr.Zero);
            try
            {
                if (InspectWindows(file) != expected) throw new IOException(Changed);
                return file;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        finally
        {
            foreach (var parent in ancestors) parent.Dispose();
        }
    }

    private static Identity InspectWindows(SafeFileHandle file)
    {
        const FileAttributes reject = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline;
        if (file.IsInvalid || GetFileType(file) != 1 || !GetFileInformationByHandle(file, out var info) ||
            info.Links != 1 || (info.Attributes & reject) != 0 || !GetBasicInfo(file, 0, out var basic, 40))
            throw new IOException(Invalid);
        long length = ((long)info.SizeHigh << 32) | info.SizeLow;
        if (length <= 0) throw new IOException(Invalid);
        if (!GetIdInfo(file, 18, out var id, 24))
            id = new WindowsFileId { Volume = info.Volume, Low = ((ulong)info.IndexHigh << 32) | info.IndexLow };
        if ((id.Low | id.High) == 0) throw new IOException(Invalid);
        return new(id.Volume, id.Low, id.High, length, basic.Modified, 0, basic.ChangedAt, 0, (int)info.Attributes);
    }

    private static int ReadWindows(SafeFileHandle handle, byte[] buffer, int count, long offset)
    {
        lock (handle)
        {
            if (!SetFilePointerEx(handle, offset, out _, 0) || !ReadFile(handle, buffer, count, out var read, IntPtr.Zero))
                throw new IOException("Unable to read the selected local file.");
            return read;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInfo
    {
        [FieldOffset(0)] internal FileAttributes Attributes;
        [FieldOffset(28)] internal uint Volume;
        [FieldOffset(32)] internal uint SizeHigh;
        [FieldOffset(36)] internal uint SizeLow;
        [FieldOffset(40)] internal uint Links;
        [FieldOffset(44)] internal uint IndexHigh;
        [FieldOffset(48)] internal uint IndexLow;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct WindowsBasicInfo
    {
        [FieldOffset(16)] internal long Modified;
        [FieldOffset(24)] internal long ChangedAt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileId
    {
        internal ulong Volume;
        internal ulong Low;
        internal ulong High;
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string path);

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare sharing, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32")]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileInfo info);

    [DllImport("kernel32", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetBasicInfo(SafeFileHandle file, int property, out WindowsBasicInfo info, int size);

    [DllImport("kernel32", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetIdInfo(SafeFileHandle file, int property, out WindowsFileId info, int size);

    [DllImport("kernel32")]
    private static extern bool SetFilePointerEx(SafeFileHandle file, long distance, out long position, int origin);

    [DllImport("kernel32")]
    private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, int size, out int read, IntPtr overlapped);
}
