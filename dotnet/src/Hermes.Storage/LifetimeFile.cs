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
        bool exclusive, string? expected = null, bool retention = false)
    {
        if (!Guid.TryParseExact(token, "N", out var idToken) || idToken == Guid.Empty || idToken.ToString("N") != token)
            throw Unavailable();
        _path = retention ? database + ".hermes-retention" : Prefix(database) + token;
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

    internal static (int NoFollow, int Directory) LinuxFlags(Architecture architecture) =>
        Hermes.Core.ProfileFileLock.LinuxFlags(architecture);

    internal static SafeFileHandle Open(string path, bool create, bool exclusive) =>
        Hermes.Core.ProfileFileLock.Open(path, create, exclusive);

    [DllImport("libc", EntryPoint = "lseek")]
    private static extern long Seek(SafeFileHandle file, long offset, int origin);

    [DllImport("kernel32")]
    private static extern bool SetFilePointerEx(SafeFileHandle file, long offset, out long position, int origin);

    [DllImport("kernel32")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int value, uint size);
}
