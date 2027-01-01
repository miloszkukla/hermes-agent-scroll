using System.Security.Cryptography;

namespace Hermes.Storage;

/// <summary>Copy state.db and its committed WAL without letting SQLite touch the source or create a shared index there.</summary>
internal sealed class HermesSnapshot : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("hermes-state-");
    internal string Database => Path.Combine(_scratch.FullName, "state.db");
    internal byte[] MainHash { get; private set; } = [];
    internal byte[]? WalHash { get; private set; }

    private HermesSnapshot() { }

    internal static HermesSnapshot Capture(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string file = Path.GetFullPath(path);
        string wal = file + "-wal", journal = file + "-journal";
        if (Inspect(file) is not { } main)
            throw new FileNotFoundException("Choose a Hermes state.db file.", file);
        if (Inspect(journal) is { Length: > 0 }) throw Changed();
        var log = Inspect(wal);
        var snapshot = new HermesSnapshot();
        try
        {
            snapshot.MainHash = Read(file, main, snapshot.Database, token);
            if (log is { } data)
                snapshot.WalHash = Read(wal, data, snapshot.Database + "-wal", token);
            if (!Read(file, main, null, token).AsSpan().SequenceEqual(snapshot.MainHash) ||
                log.HasValue && !Read(wal, log.Value, null, token).AsSpan().SequenceEqual(snapshot.WalHash) ||
                Inspect(file) != main || Inspect(wal) != log || Inspect(journal) is { Length: > 0 })
                throw Changed();
            return snapshot;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    private readonly record struct Stamp(DatabaseIdentity File, long Length);

    private static Stamp? Inspect(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                DatabaseIdentity.Read(path) is not { } file)
                throw new IOException("The source database and its sidecars must be regular files without links.");
            return new(file, new FileInfo(path).Length);
        }
        catch (FileNotFoundException) { return null; }
    }

    private static IOException Changed() =>
        new("The original session database is changing. Close the original Hermes process and preview again.");

    private static byte[] Read(string path, Stamp expected, string? destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Inspect(path) != expected) throw Changed();
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = destination == null ? null : new FileStream(destination, FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        while (source.Position < expected.Length)
        {
            token.ThrowIfCancellationRequested();
            int read = source.Read(buffer, 0, (int)Math.Min(expected.Length - source.Position, buffer.Length));
            if (read == 0) throw Changed();
            hash.AppendData(buffer, 0, read);
            target?.Write(buffer, 0, read);
        }
        if (Inspect(path) != expected) throw Changed();
        return hash.GetHashAndReset();
    }

    public void Dispose() => _scratch.Delete(recursive: true);
}
