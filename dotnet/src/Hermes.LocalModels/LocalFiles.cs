using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hermes.LocalModels;

/// <summary>Operator-selected files stay open from inspection through the launch decision.</summary>
internal static partial class LocalFiles
{
    internal const int MaxHeaderBytes = 64 * 1024 * 1024;
    private const string Invalid = "Choose an existing, nonempty local file without symbolic links, hard links or special devices.";
    internal const string Changed = "A selected local file changed. Inspect the files and approve the launch again.";

    internal readonly record struct Identity(ulong Device, ulong FileId, ulong FileIdHigh, long Length,
        long Modified, long ModifiedNanos, long ChangedAt, long ChangedNanos, int Mode)
    {
        internal DateTime LastWriteTimeUtc => OperatingSystem.IsWindows()
            ? DateTime.FromFileTimeUtc(Modified)
            : DateTimeOffset.FromUnixTimeSeconds(Modified).UtcDateTime.AddTicks(ModifiedNanos / 100);
    }

    // Configuration validation is lexical only. Neither paths nor environment variables are probed.
    internal static string ValidatePath(string path, bool executable)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format ||
                r == Rune.ReplacementChar))
            throw new ArgumentException("Choose an absolute local path without control characters or network prefixes.");
        if (OperatingSystem.IsWindows())
        {
            path = path.Replace('/', '\\');
            if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path.AsSpan(2).Contains(':'))
                throw new ArgumentException("Choose a local drive path without a device prefix or alternate data stream.");
        }

        var root = Path.GetPathRoot(path)!;
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar))
            if (part is "" or "." or ".." || OperatingSystem.IsWindows() && InvalidWindowsName(part))
                throw new ArgumentException("Choose a direct local path without relative components or device names.");
        if (!executable && !path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a GGUF model file.");
        if (executable && OperatingSystem.IsWindows() && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a Windows .exe file for llama-server.");
        return Path.GetFullPath(path);
    }

    internal static LocalFile OpenExecutable(string path, CancellationToken token = default) => Open(path, true, token);
    internal static LocalFile OpenModel(string path, CancellationToken token = default) => Open(path, false, token);

    private static LocalFile Open(string path, bool executable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var full = ValidatePath(path, executable);
        var handle = Acquire(full, executable);
        try
        {
            var identity = Inspect(handle);
            string? digest = null;
            if (executable)
            {
                CheckExecutable(handle, identity.Length);
                digest = Digest(handle, identity.Length, token);
                if (Inspect(handle) != identity) throw new IOException(Changed);
            }
            token.ThrowIfCancellationRequested();
            return new LocalFile(full, handle, identity, digest);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static SafeFileHandle Acquire(string path, bool executable) =>
        OperatingSystem.IsWindows() ? OpenWindows(path, executable) : OpenUnix(path, executable);

    internal static Identity Inspect(SafeFileHandle file) =>
        OperatingSystem.IsWindows() ? InspectWindows(file) : InspectUnix(file);

    internal static int ReadAt(SafeFileHandle handle, byte[] buffer, int count, long offset)
    {
        if (OperatingSystem.IsWindows())
            return ReadWindows(handle, buffer, count, offset);
        var size = PRead(handle, buffer, (nuint)count, offset);
        if (size < 0 || size > count) throw new IOException("Unable to read the selected local file.");
        return (int)size;
    }

    internal static string Digest(SafeFileHandle handle, long length, CancellationToken token,
        Stream? copy = null, Action<long>? check = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        for (long offset = 0; offset < length;)
        {
            token.ThrowIfCancellationRequested();
            var size = ReadAt(handle, buffer, (int)Math.Min(buffer.Length, length - offset), offset);
            if (size == 0) throw new IOException(Changed);
            check?.Invoke(offset);
            copy?.Write(buffer, 0, size);
            hash.AppendData(buffer, 0, size);
            offset += size;
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

internal sealed class LocalFile : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly LocalFiles.Identity _identity;
    internal LocalFiles.Identity Identity => _identity;
    internal string Path { get; }
    internal long Length => _identity.Length;
    internal DateTime LastWriteTimeUtc => _identity.LastWriteTimeUtc;
    internal string? Sha256 { get; }

    internal LocalFile(string path, SafeFileHandle handle, LocalFiles.Identity identity, string? digest)
    {
        Path = path;
        _handle = handle;
        _identity = identity;
        Sha256 = digest;
    }

    internal Stream OpenHeader(int maxBytes = LocalFiles.MaxHeaderBytes)
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        if (maxBytes is <= 0 or > LocalFiles.MaxHeaderBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        return new HeaderStream(_handle, Length, maxBytes);
    }

    // Assembly reads tensor ranges from the already inspected handle. The header parser
    // continues to use its separately bounded OpenHeader view.
    internal Stream OpenData() => OpenData(_handle, Length);

    internal static Stream OpenData(SafeFileHandle handle, long length) => new HeaderStream(handle, length, length);

    internal void Recheck(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        token.ThrowIfCancellationRequested();
        if (LocalFiles.Inspect(_handle) != _identity ||
            Sha256 != null && LocalFiles.Digest(_handle, Length, token) != Sha256)
            throw new IOException(LocalFiles.Changed);
        // Reopen the current path last, after hashing. A renamed parent or replacement at the
        // old path cannot be detected by checking only the already-open handle.
        using var current = LocalFiles.Acquire(Path, Sha256 != null);
        if (LocalFiles.Inspect(current) != _identity || LocalFiles.Inspect(_handle) != _identity)
            throw new IOException(LocalFiles.Changed);
        token.ThrowIfCancellationRequested();
    }

    internal string ReadDigest(CancellationToken token, Stream? copy = null, Action<long>? check = null)
    {
        Recheck(token);
        var digest = LocalFiles.Digest(_handle, Length, token, copy, check);
        Recheck(token);
        return digest;
    }

    internal void RequireOwner() => LocalFiles.RequireOwner(_handle);

    public void Dispose() => _handle.Dispose();

    // Preserve the actual file length for validating tensor extents. Only the leading header
    // can be read with OpenHeader. Neither view owns the handle or a model-sized buffer.
    private sealed class HeaderStream(SafeFileHandle handle, long length, long limit) : Stream
    {
        private byte[] _scratch = [];
        private long _position;
        private bool _disposed;
        public override bool CanRead => !_disposed && !handle.IsClosed;
        public override bool CanSeek => CanRead;
        public override bool CanWrite => false;
        public override long Length { get { EnsureOpen(); return length; } }
        public override long Position
        {
            get { EnsureOpen(); return _position; }
            set => Seek(value, SeekOrigin.Begin);
        }

        private void EnsureOpen() => ObjectDisposedException.ThrowIf(!CanRead, this);

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            EnsureOpen();
            if (buffer.IsEmpty || _position == length) return 0;
            if (_position >= limit) throw new InvalidDataException("The GGUF header exceeds the read limit.");
            var count = (int)Math.Min(Math.Min(length, limit) - _position, Math.Min(buffer.Length, 64 * 1024));
            if (_scratch.Length < count) _scratch = new byte[Math.Max(256, count)];
            var read = LocalFiles.ReadAt(handle, _scratch, count, _position);
            if (read == 0) throw new IOException(LocalFiles.Changed);
            _scratch.AsSpan(0, read).CopyTo(buffer);
            _position += read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override int ReadByte()
        {
            Span<byte> value = stackalloc byte[1];
            return Read(value) == 1 ? value[0] : -1;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            EnsureOpen();
            long start = origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => _position,
                SeekOrigin.End => length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (offset < -start || offset > Math.Min(length, limit) - start)
                throw new InvalidDataException("The requested position is outside the GGUF header.");
            return _position = start + offset;
        }

        public override void Flush() => EnsureOpen();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            _scratch = [];
            base.Dispose(disposing);
        }
    }
}
