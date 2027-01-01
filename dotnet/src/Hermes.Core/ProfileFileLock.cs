using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Core;

// A native ledger may be initialized lazily by a caller that has no AgentHost.
// Take the existing profile admission lock *before* a first create can race a
// maintenance check for absence. Standalone stores never create profile files.
internal static class ProfileLedgerGuard
{
    internal static string Folder(string home) => Path.Combine(ProfileFileLock.PhysicalPath(home), ".retention");

    internal static IDisposable? Enter(string databasePath)
    {
        string path = Path.GetFullPath(databasePath);
        var name = Path.GetFileName(path);
        string home = Path.GetDirectoryName(path)!;
        if (name.Equals("outbound.sqlite", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(home).Equals("a2a", StringComparison.OrdinalIgnoreCase))
            home = Path.GetDirectoryName(home)!;
        else if (name.ToLowerInvariant() is not ("routines.db" or "api-routines.db" or "kanban.db" or "messaging.db"
            or "api-sessions.db" or "api-turns.db" or "desktop-drafts.db"))
            return null;
        string folder = Folder(home);
        try { File.GetAttributes(folder); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        return ProfileFileLock.Open(Path.Combine(folder, "entry"), create: false, exclusive: false);
    }
}

// Use kernel locks independent of thread and runtime directory. Unix traversal
// opens each directory without following links and never blocks on a special file.
internal sealed class ProfileFileLock : IDisposable
{
    private int _released;
    internal SafeFileHandle Handle { get; }
    private ProfileFileLock(SafeFileHandle handle) => Handle = handle;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        try
        {
            // Each owner opens independently. An unrelated fork may hold a copy
            // until exec, so close alone cannot guarantee immediate reacquisition.
            const int Unlock = 8;
            if (!OperatingSystem.IsWindows()) _ = Flock(Handle, Unlock);
        }
        finally { Handle.Dispose(); }
    }

    private static IOException Unavailable() => new("A local operation marker is busy or unavailable.");

    // macOS may put a standard temporary directory under /var/folders or /tmp.
    // Resolve just the OS's first-level aliases. Keep all user-chosen components link-free.
    internal static string PhysicalPath(string path)
    {
        if (!OperatingSystem.IsMacOS() || !(path == "/var" || path.StartsWith("/var/", StringComparison.Ordinal) ||
            path == "/tmp" || path.StartsWith("/tmp/", StringComparison.Ordinal))) return path;
        string alias = path[..4];
        var link = new DirectoryInfo(alias).LinkTarget;
        if (link == null) return path;
        if (Path.GetFullPath(link, "/") != "/private" + alias) throw Unavailable();
        return "/private" + path;
    }

    internal static (int NoFollow, int Directory) LinuxFlags(Architecture architecture) => architecture switch
    {
        Architecture.Arm or Architecture.Arm64 => (0x8000, 0x4000),
        Architecture.X86 or Architecture.X64 => (0x20000, 0x10000),
        _ => throw new PlatformNotSupportedException("Unsupported Linux file locking architecture.")
    };

    internal static ProfileFileLock Open(string path, bool create, bool exclusive)
    {
        if (OperatingSystem.IsWindows())
        {
            for (var directory = Path.GetDirectoryName(path); directory != null; directory = Path.GetDirectoryName(directory))
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw Unavailable();
            const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000, OpenReparsePoint = 0x200000;
            var handle = CreateFileW(path, Read | (create ? Write : 0) | (exclusive ? Delete : 0),
                exclusive ? 0u : 1u, 0, create ? 1u : 3u, OpenReparsePoint, 0);
            if (!handle.IsInvalid) return new(handle);
            handle.Dispose();
            throw Unavailable();
        }

        bool mac = OperatingSystem.IsMacOS();
        path = PhysicalPath(path);
        const int ReadWrite = 2, Exclusive = 2, Shared = 1, Nonblocking = 4;
        var (noFollow, directoryOnly) = mac ? (0x100, 0x100000) : LinuxFlags(RuntimeInformation.ProcessArchitecture);
        int safe = noFollow | (mac ? 0x1000004 : 0x80800); // O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK
        int directoryFlags = safe | directoryOnly;
        int directoryFd = OpenAt(mac ? -2 : -100, "/", directoryFlags, 0);
        if (directoryFd < 0) throw Unavailable();
        int descriptor;
        try
        {
            foreach (string part in Path.GetDirectoryName(path)!.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                int next = OpenAt(directoryFd, part, directoryFlags, 0);
                if (next < 0) throw Unavailable();
                Close(directoryFd);
                directoryFd = next;
            }
            int flags = safe | (create ? ReadWrite | (mac ? 0xa00 : 0xc0) : 0);
            const int userOnly = 0x180; // 0600
            string name = Path.GetFileName(path);
            descriptor = create && mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? CreateAtDarwinArm64(directoryFd, name, flags, 0, 0, 0, 0, 0, userOnly)
                : OpenAt(directoryFd, name, flags, userOnly);
        }
        finally { Close(directoryFd); }
        if (descriptor < 0) throw Unavailable();
        if (Flock(descriptor, (exclusive ? Exclusive : Shared) | Nonblocking) == 0) return new(new(descriptor, true));
        Close(descriptor);
        throw Unavailable();
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern int OpenAt(int directory, string path, int flags, int mode);

    // Darwin arm64 passes openat's variadic mode on the stack, after x0–x7.
    [DllImport("libc", EntryPoint = "openat")]
    private static extern int CreateAtDarwinArm64(int directory, string path, int flags,
        nint x3, nint x4, nint x5, nint x6, nint x7, int mode);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);

    [DllImport("libc", EntryPoint = "flock")]
    private static extern int Flock(int descriptor, int operation);

    [DllImport("libc", EntryPoint = "flock")]
    private static extern int Flock(SafeFileHandle descriptor, int operation);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
}
