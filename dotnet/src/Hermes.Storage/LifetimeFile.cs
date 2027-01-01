using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Storage;

// The kernel owns the lock, not the thread. Readers share a probe so two observers
// cannot mistake one another for a live publisher. Only a creator or collector
// holds an exclusive lock. No open operation can recreate a lost marker.
internal sealed class LifetimeFile : IDisposable
{
    private readonly SafeFileHandle _file;
    private readonly string _path;
    private readonly byte[] _proof;
    private readonly DatabaseIdentity _fileId;
    private readonly bool _exclusive;
    internal string Stamp { get; }

    internal static string Prefix(string database) => database + ".hermes-live-";

    internal LifetimeFile(string database, DatabaseIdentity databaseId, string token, bool create,
        bool exclusive, string? expected = null)
    {
        if (!Guid.TryParseExact(token, "N", out var idToken) || idToken == Guid.Empty || idToken.ToString("N") != token)
            throw Unavailable();
        _path = Prefix(database) + token;
        _exclusive = exclusive;
        if (!create && !OperatingSystem.IsWindows() && DatabaseIdentity.Read(_path) == null)
            throw Unavailable();
        _file = Open(_path, create, exclusive);
        try
        {
            var (id, _, _) = DatabaseIdentity.MarkerIdentity(_file) ?? throw Unavailable();
            _fileId = id;
            string header = $"H2-{databaseId.Device:x16}{databaseId.FileId:x16}-{id.Device:x16}{id.FileId:x16}-{token}-";
            const int timestampLength = 33, proofLength = 32;
            if (expected != null && (expected.Length != timestampLength + header.Length + proofLength ||
                !expected.AsSpan(timestampLength).StartsWith(header, StringComparison.Ordinal))) throw Unavailable();
            if (create)
            {
                _proof = Encoding.ASCII.GetBytes(header + Guid.NewGuid().ToString("N"));
                RandomAccess.Write(_file, _proof, 0);
                RandomAccess.FlushToDisk(_file);
            }
            else
            {
                _proof = new byte[header.Length + proofLength];
                if (!Read(_proof) || !_proof.AsSpan(0, header.Length).SequenceEqual(Encoding.ASCII.GetBytes(header)) ||
                    !Guid.TryParseExact(Encoding.ASCII.GetString(_proof, header.Length, proofLength), "N", out _))
                    throw Unavailable();
            }
            Stamp = Identity();
            if (expected != null && Stamp != expected) throw Unavailable();
            Recheck();
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    private string Identity()
    {
        var (id, birth, fraction) = DatabaseIdentity.MarkerIdentity(_file) ?? throw Unavailable();
        if (id != _fileId || (!OperatingSystem.IsWindows() && DatabaseIdentity.Read(_path) != id))
            throw Unavailable();
        return $"{birth:x16}{fraction:x16}-{Encoding.ASCII.GetString(_proof)}";
    }

    private bool Read(Span<byte> buffer)
    {
        // An imported descriptor can use sequential I/O even with RandomAccess.
        // Rewind the private file description before each bounded verification.
        if (OperatingSystem.IsWindows() ? !SetFilePointerEx(_file, 0, out _, 0) : Seek(_file, 0, 0) != 0)
            return false;
        return RandomAccess.GetLength(_file) == buffer.Length && RandomAccess.Read(_file, buffer, 0) == buffer.Length;
    }

    internal void Recheck()
    {
        Span<byte> copy = stackalloc byte[_proof.Length];
        if (!Read(copy) || !copy.SequenceEqual(_proof) || Identity() != Stamp) throw Unavailable();
    }

    internal void Delete()
    {
        if (!_exclusive) throw new InvalidOperationException();
        Recheck();
        if (OperatingSystem.IsWindows())
        {
            // Delete by handle, never by reopening the name after dropping the lock.
            int remove = 1;
            if (!SetFileInformationByHandle(_file, 4, ref remove, sizeof(int))) throw Unavailable();
            return;
        }

        // If a different entry raced the rename, put it back and never unlink it.
        string quarantine = _path + "." + Guid.NewGuid().ToString("N");
        File.Move(_path, quarantine, true);
        if (DatabaseIdentity.Read(quarantine) != _fileId)
        {
            File.Move(quarantine, _path);
            throw Unavailable();
        }
        File.Delete(quarantine);
    }

    public void Dispose() => _file.Dispose();

    private static IOException Unavailable() => new("A local operation marker is busy or unavailable.");

    internal static (int NoFollow, int Directory) LinuxFlags(Architecture architecture) => architecture switch
    {
        Architecture.Arm or Architecture.Arm64 => (0x8000, 0x4000),
        Architecture.X86 or Architecture.X64 => (0x20000, 0x10000),
        _ => throw new PlatformNotSupportedException("Unsupported Linux file locking architecture.")
    };

    private static SafeFileHandle Open(string path, bool create, bool exclusive)
    {
        if (OperatingSystem.IsWindows())
        {
            for (var directory = Path.GetDirectoryName(path); directory != null; directory = Path.GetDirectoryName(directory))
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw Unavailable();
            const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000, OpenReparsePoint = 0x200000;
            var handle = CreateFileW(path, Read | (create ? Write : 0) | (exclusive ? Delete : 0),
                exclusive ? 0u : 1u, 0, create ? 1u : 3u, OpenReparsePoint, 0);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            throw Unavailable();
        }

        bool mac = OperatingSystem.IsMacOS();
        if (mac && (path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal)))
            path = "/private" + path;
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
        if (Flock(descriptor, (exclusive ? Exclusive : Shared) | Nonblocking) == 0) return new(descriptor, true);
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

    [DllImport("libc", EntryPoint = "lseek")]
    private static extern long Seek(SafeFileHandle file, long offset, int origin);

    [DllImport("kernel32")]
    private static extern bool SetFilePointerEx(SafeFileHandle file, long offset, out long position, int origin);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int value, uint size);
}
