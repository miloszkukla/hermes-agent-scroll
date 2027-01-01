using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Hermes.Tools;

internal sealed class GitSource(FileAccessPolicy files, CancellationToken token, FileAccessPolicy? admin = null)
{
    internal const int BlobLimit = 1024 * 1024;
    internal const int EntryLimit = 65_536;
    private int _remaining = 128 * 1024 * 1024;
    private int _entries = EntryLimit;
    private readonly Dictionary<(FileAccessPolicy Scope, string Path), FileAccessPolicy.FileStamp?> _observed = new();
    internal int HashBytes { get; set; } = 20;
    internal int Remaining => _remaining;
    internal FileAccessPolicy Files => files;
    internal bool Linked => admin != null;
    internal CancellationToken Token => token;

    // HEAD, index and per-worktree configuration belong to this checkout. Only shared
    // objects, ordinary refs, repository configuration and exclude rules use the common dir.
    private FileAccessPolicy Metadata(string path) =>
        admin != null && path is "HEAD" or "index" or "config.worktree" ? admin : files;

    internal static void Require(bool valid)
    {
        if (!valid)
            throw new InvalidDataException("Invalid Git data.");
    }

    internal void Charge(int bytes)
    {
        token.ThrowIfCancellationRequested();
        if (bytes < 0 || bytes > _remaining)
            throw new InvalidOperationException("The Git preview reached its read limit. Select fewer paths.");
        _remaining -= bytes;
    }

    internal string[] Entries(FileAccessPolicy scope, string relative)
    {
        var path = scope.Resolve(relative);
        var before = FileAccessPolicy.Stamp(path, directory: true);
        Require(before.Device == FileAccessPolicy.Stamp(scope.Root, directory: true).Device);
        var names = new List<string>();
        foreach (var item in Directory.EnumerateFileSystemEntries(path))
        {
            token.ThrowIfCancellationRequested();
            if (--_entries < 0)
                throw new InvalidOperationException("The Git preview reached its entry limit. Select fewer paths.");
            names.Add(Path.GetFileName(item));
        }
        Require(before == FileAccessPolicy.Stamp(scope.Resolve(relative), directory: true));
        names.Sort(StringComparer.Ordinal);
        return names.ToArray();
    }

    internal static FileAttributes? Attributes(FileAccessPolicy scope, string relative)
    {
        var path = scope.Resolve(relative);
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal bool Exists(string path) => Attributes(Metadata(path), path) != null;

    internal bool Observe(string path) => Observe(Metadata(path), path);

    // Include absent files. An ignore list appearing during enumeration must invalidate the preview too.
    internal bool Observe(FileAccessPolicy scope, string path)
    {
        Charge(2 * path.Length);
        var exists = Attributes(scope, path) != null;
        _observed.Add((scope, path), exists ? FileAccessPolicy.Stamp(scope.Resolve(path)) : null);
        return exists;
    }

    internal void Recheck()
    {
        foreach (var ((scope, path), stamp) in _observed)
        {
            token.ThrowIfCancellationRequested();
            Require(stamp == (Attributes(scope, path) == null ? null : FileAccessPolicy.Stamp(scope.Resolve(path))));
        }
    }

    internal byte[] Read(string path, int maxLength) => Read(Metadata(path), path, maxLength, out _);

    internal byte[] Read(FileAccessPolicy scope, string path, int maxLength, out bool executable)
    {
        using var stream = scope.OpenGitFile(path, out var stamp);
        var size = stream.Length;
        Require(size <= maxLength);
        var length = (int)size;
        Charge(length);
        var result = new byte[length];
        stream.ReadExactly(result);
        executable = !OperatingSystem.IsWindows() && (File.GetUnixFileMode(stream.SafeFileHandle) & UnixFileMode.UserExecute) != 0;
        Require(stream.Length == length && FileAccessPolicy.Stamp(scope.Resolve(path)) == stamp);
        return result;
    }

    internal byte[] Hash(string type, ReadOnlySpan<byte> content)
    {
        using var sha = IncrementalHash.CreateHash(HashBytes == 20 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{type} {content.Length}\0")));
        sha.AppendData(content);
        return sha.GetHashAndReset();
    }

    internal void VerifyChecksum(ReadOnlySpan<byte> data)
    {
        Require(data.Length >= HashBytes);
        var payload = data[..^HashBytes];
        var checksum = HashBytes == 20 ? SHA1.HashData(payload) : SHA256.HashData(payload);
        Require(data[^HashBytes..].SequenceEqual(checksum));
    }

    internal static int Number(ReadOnlySpan<byte> bytes, int at)
    {
        Require(at >= 0 && at <= bytes.Length - 4);
        return BinaryPrimitives.ReadInt32BigEndian(bytes[at..]);
    }

    // Pack offset deltas and version 4 index path compression share this encoding.
    internal static long Distance(Func<int> next)
    {
        var b = next();
        long value = b & 127;
        while ((b & 128) != 0)
        {
            Require(value < (long.MaxValue >> 7));
            b = next();
            value = ((value + 1) << 7) | (uint)(b & 127);
        }
        return value;
    }
}
