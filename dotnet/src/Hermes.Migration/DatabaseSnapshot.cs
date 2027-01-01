using System.Security.Cryptography;
using Hermes.Tools;

namespace Hermes.Migration;

internal sealed partial class MigrationSource
{
    // Even a read-only SQLite connection may create -shm beside a WAL database.
    // Open only a disposable copy. Rebuild the shared index there from the WAL.
    private void CopyDatabase()
    {
        if (InSource(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException("The system temporary directory must be outside the source home.");
        _snapshot = Directory.CreateTempSubdirectory("hermes-migration-");
        string journal = _source.Resolve("state.db-journal");
        string wal = _source.Resolve("state.db-wal");
        if (File.Exists(journal) && new FileInfo(journal).Length != 0)
            throw Changed();

        byte[] main = ReadDatabaseFile("state.db", copy: true);
        byte[]? log = File.Exists(wal) ? ReadDatabaseFile("state.db-wal", copy: true) : null;
        if (!main.AsSpan().SequenceEqual(ReadDatabaseFile("state.db", copy: false)) ||
            File.Exists(wal) != (log != null) ||
            log != null && !log.AsSpan().SequenceEqual(ReadDatabaseFile("state.db-wal", copy: false)) ||
            File.Exists(journal) && new FileInfo(journal).Length != 0)
            throw Changed();
        Include("state.db", main);
        if (log != null)
            Include("state.db-wal", log);
    }

    private static IOException Changed() =>
        new("The original session database is changing. Close the original Hermes process and preview again.");

    private byte[] ReadDatabaseFile(string name, bool copy)
    {
        _token.ThrowIfCancellationRequested();
        string path = _source.Resolve(name);
        if (!FileAccessPolicy.IsRegular(path))
            throw new IOException("The source database and WAL must be regular files without links.");
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = copy ? new FileStream(Path.Join(_snapshot!.FullName, name), FileMode.CreateNew,
            FileAccess.Write, FileShare.None) : null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long length = source.Length;
        while (source.Position < length)
        {
            _token.ThrowIfCancellationRequested();
            int read = source.Read(buffer, 0, (int)Math.Min(length - source.Position, buffer.Length));
            if (read == 0)
                throw Changed();
            hash.AppendData(buffer, 0, read);
            target?.Write(buffer, 0, read);
        }
        if (source.Length != length || !FileAccessPolicy.IsRegular(_source.Resolve(name)))
            throw Changed();
        return hash.GetHashAndReset();
    }
}
