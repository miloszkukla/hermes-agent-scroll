using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Tools;

/// <summary>One exclusive directory rename on a single volume. Never copy, merge or overwrite.</summary>
internal sealed class CuratorTransfer : IDisposable
{
    private readonly string _from;
    private readonly string _to;
    private readonly List<(string Path, FileAccessPolicy.FileStamp Stamp, SafeFileHandle Handle)> _held = [];

    internal CuratorTransfer(string from, string to)
    {
        _from = from;
        _to = to;
        try
        {
            Hold(Path.GetDirectoryName(from)!);
            Hold(Path.GetDirectoryName(to)!);
            Hold(from, true);
            if (_held.Any(h => h.Stamp.Device != _held[0].Stamp.Device) || LibraryIdentity.Exists(to))
                throw new IOException();
        }
        catch
        {
            Dispose();
            throw;
        }

        void Hold(string path, bool source = false)
        {
            FileAccessPolicy.RejectLinkedAncestors(path);
            var stamp = FileAccessPolicy.Stamp(path, directory: true);
            var handle = OperatingSystem.IsWindows() && !source
                ? FileAccessPolicy.PreventInstructionsFolderMove(path, stamp)
                : FileAccessPolicy.HoldPlanFolder(path, stamp);
            _held.Add((path, stamp, handle));
        }
    }

    internal void Move()
    {
        foreach (var item in _held)
        {
            FileAccessPolicy.RejectLinkedAncestors(item.Path);
            FileAccessPolicy.CheckPlanHandle(item.Handle, item.Stamp, directory: true);
            if (FileAccessPolicy.Stamp(item.Path, directory: true) != item.Stamp) throw new IOException();
        }
        if (LibraryIdentity.Exists(_to)) throw new IOException();
        if (OperatingSystem.IsWindows()) Directory.Move(_from, _to);
        else FileAccessPolicy.RenameCuratorFolder(_held[0].Handle, Path.GetFileName(_from),
            _held[1].Handle, Path.GetFileName(_to));
        FileAccessPolicy.SyncCuratorParent(_held[1].Path);
        FileAccessPolicy.SyncCuratorParent(_held[0].Path);
        if (FileAccessPolicy.Stamp(_to, directory: true) != _held[2].Stamp ||
            LibraryIdentity.Exists(_from)) throw new IOException();
    }

    public void Dispose()
    {
        foreach (var item in _held) item.Handle.Dispose();
        _held.Clear();
    }
}

internal sealed partial class FileAccessPolicy
{
    internal static void RenameCuratorFolder(SafeFileHandle source, string oldName, SafeFileHandle target, string name)
    {
        const uint NoReplace = 1, Exclusive = 4;
        int result = OperatingSystem.IsLinux() ? LinuxRenameAt(source, oldName, target, name, NoReplace)
            : OperatingSystem.IsMacOS() ? DarwinRenameAt(source, oldName, target, name, Exclusive) : -1;
        if (result != 0) throw new IOException("An exclusive folder move is unavailable.");
    }

    internal static void SyncCuratorParent(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        RejectLinkedAncestors(path);
        var arch = RuntimeInformation.ProcessArchitecture;
        int flags = OperatingSystem.IsLinux()
            ? 0x80000 | LinuxNoFollow(arch) | (arch is Architecture.Arm64 or Architecture.Arm ? 0x4000 : 0x10000)
            : 0x100000 | 0x100 | 0x1000000;
        var stamp = Stamp(path, directory: true);
        using var handle = new SafeFileHandle(OpenReadOnly(path, flags), ownsHandle: true);
        CheckPlanHandle(handle, stamp, directory: true);
        if (SyncDirectory(handle) != 0) throw new IOException("The curator directory could not be flushed.");
    }

    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int SyncDirectory(SafeFileHandle directory);
}
