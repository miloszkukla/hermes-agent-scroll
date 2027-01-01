using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Hermes.LocalModels;
using Microsoft.Win32.SafeHandles;
using static Hermes.Tools.FileAccessPolicy;

namespace Hermes.Application;

/// <summary>Bind the numbered names to one directory and keep every original file open through publication.</summary>
internal sealed class ModelAssemblySources : IDisposable
{
    private readonly string _directory;
    private readonly FileStamp _stamp;
    private readonly SafeFileHandle? _pin;
    private readonly List<LocalFile> _files = [];
    private readonly List<Stream> _views = [];
    private readonly List<string> _hashes = [];
    internal IReadOnlyList<Stream> Views => _views;
    internal long Bytes { get; }

    internal ModelAssemblySources(string firstPath, Action<string> validate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        validate(firstPath);
        var path = LocalFiles.ValidatePath(firstPath, executable: false);
        var leaf = Path.GetFileName(path);
        const string first = "-00001-of-";
        const string extension = ".gguf";
        const int suffix = 20;
        if (leaf.Length <= suffix || string.IsNullOrWhiteSpace(leaf[..^suffix]) ||
            !leaf.AsSpan(^suffix).StartsWith(first, StringComparison.Ordinal) ||
            !leaf.EndsWith(extension, StringComparison.Ordinal) ||
            !int.TryParse(leaf.AsSpan(^10..^5), NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            count is < 2 or > GgufAssembly.MaxParts || GgufReader.IsCompanionName(leaf))
            throw new ArgumentException("Choose the first of 2 to 32 text model parts, for example NAME-00001-of-00002.gguf.");
        _directory = Path.GetDirectoryName(path)!;
        try
        {
            string stem = leaf[..^suffix];
            for (int i = 1; i <= count; i++)
            {
                string name = FormattableString.Invariant($"{stem}-{i:D5}-of-{count:D5}.gguf");
                string member = Path.Join(_directory, name);
                validate(member);
                var part = LocalFiles.OpenModel(member, token);
                _files.Add(part);
                if (i == 1)
                {
                    // LocalFiles first rejects remote drives and walks ancestors without following links.
                    _stamp = Stamp(_directory, directory: true);
                    _pin = OperatingSystem.IsWindows() ? PreventInstructionsFolderMove(_directory, _stamp) : HoldPlanFolder(_directory, _stamp);
                }
                if (part.Length > GgufReader.MaxFileBytes - Bytes)
                    throw new InvalidDataException("A split set can contain at most 1 TiB.");
                if (_files.Take(i - 1).Any(other => other.Identity == part.Identity))
                    throw new InvalidDataException("Two part names refer to the same file.");
                Bytes += part.Length;
                _views.Add(part.OpenData());
            }
            Check(token);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Check(CancellationToken token, Action<string>? validate = null)
    {
        token.ThrowIfCancellationRequested();
        foreach (var file in _files)
        {
            validate?.Invoke(file.Path);
            file.Recheck(token);
        }
        if (Stamp(_directory, directory: true) != _stamp)
            throw new IOException("The model source directory changed. Select the first part again.");
    }

    internal void Hash(bool recheck, IProgress<long> progress, CancellationToken token)
    {
        long done = 0;
        for (int i = 0; i < _files.Count; i++)
        {
            var file = _files[i];
            string digest = file.ReadDigest(token, check: offset => progress.Report(done + offset));
            if (!recheck) _hashes.Add(digest);
            else if (_hashes[i] != digest) throw new IOException("A source part changed after review.");
            done += file.Length;
            progress.Report(done);
        }
        Check(token);
    }

    internal void Describe(StringBuilder text)
    {
        for (int i = 0; i < _files.Count; i++)
        {
            var file = _files[i];
            text.Append(CultureInfo.InvariantCulture, $"Part {i + 1} of {_files.Count}   {file.Path}\n");
            text.Append(CultureInfo.InvariantCulture, $"Size   {file.Length:N0} bytes\nSHA-256   {_hashes[i]}\n\n");
        }
    }

    public void Dispose()
    {
        foreach (var view in _views) view.Dispose();
        foreach (var file in _files) file.Dispose();
        _pin?.Dispose();
    }
}

/// <summary>First pass of the actual writer, without producing a file or allocating the merged model.</summary>
internal sealed class ModelAssemblyDigest(long expected) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _written;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _written;
    public override long Position { get => _written; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length > expected - _written) throw new InvalidDataException("The merged model exceeded its planned size.");
        _hash.AppendData(buffer);
        _written += buffer.Length;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    internal string Finish()
    {
        if (_written != expected) throw new InvalidDataException("The merged model was shorter than planned.");
        return Convert.ToHexStringLower(_hash.GetHashAndReset());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}
