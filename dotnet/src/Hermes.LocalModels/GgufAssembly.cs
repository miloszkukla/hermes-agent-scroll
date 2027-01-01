using System.Text;

namespace Hermes.LocalModels;

/// <summary>
/// A single-file GGUF projection over caller-owned, ordered, seekable parts. Keep the same handles open
/// for both the approval hash and staged copy. The owner checks file identity and whole-file digests.
/// </summary>
internal sealed class GgufAssembly
{
    internal const int MaxParts = 32;
    private const int ChunkSize = 64 * 1024;
    private static readonly byte[] Padding = new byte[GgufReader.MaxAlignment];
    private readonly Stream[] _sources;
    private readonly long[] _lengths;
    private readonly GgufReader.SplitPlan _plan;
    private int _writing;

    internal int PartCount => _sources.Length;
    internal long SourceBytes { get; }
    internal long OutputBytes => _plan.Length;
    internal GgufHeader Header { get; }

    private GgufAssembly(Stream[] sources, long[] lengths, GgufReader.SplitPlan plan, GgufHeader header)
    {
        _sources = sources;
        _lengths = lengths;
        _plan = plan;
        Header = header;
        SourceBytes = lengths.Sum();
    }

    // GgufReader consumes only headers but checks tensor ranges against the complete file length.
    private sealed class Projection(GgufReader.SplitPlan plan) : MemoryStream(plan.Prefix, writable: false)
    {
        public override long Length => plan.Length;
    }

    internal static GgufAssembly Read(IReadOnlyList<Stream> parts, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(parts);
        token.ThrowIfCancellationRequested();
        if (parts.Count is < 2 or > MaxParts) throw new InvalidDataException("Choose a set of 2 to 32 GGUF parts.");
        var sources = new Stream[parts.Count];
        var lengths = new long[sources.Length];
        long bytes = 0;
        for (int i = 0; i < sources.Length; i++)
        {
            var stream = parts[i];
            if (stream == null || !stream.CanRead || !stream.CanSeek)
                throw new ArgumentException("Supply readable, seekable GGUF parts.", nameof(parts));
            if (sources.Any(source => ReferenceEquals(source, stream)))
                throw new InvalidDataException("A GGUF part was supplied more than once.");
            sources[i] = stream;
            long length = lengths[i] = stream.Length;
            if (length < 24 || length > GgufReader.MaxFileBytes - bytes)
                throw new InvalidDataException("The GGUF parts are incomplete or exceed 1 TiB in total.");
            bytes += length;
        }

        long[] positions = sources.Select(source => source.Position).ToArray();
        try
        {
            var plan = GgufReader.ReadSplitPlan(sources, token);
            // Reparse exactly what the writer will emit. This applies the standalone reader's global
            // name set, model-wide architecture rules and tensor layout checks across shard boundaries.
            using var preview = new Projection(plan);
            var header = GgufReader.Read(preview, "assembled.gguf", token);
            if (header.Role != GgufRole.Model)
                throw new InvalidDataException("Only a complete GGUF model can be assembled.");
            var assembly = new GgufAssembly(sources, lengths, plan, header);
            assembly.CheckLengths();
            return assembly;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("A split GGUF header is truncated.", ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("A split GGUF size or dimension exceeds its supported range.", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("A split GGUF header contains invalid UTF-8.", ex);
        }
        finally { Restore(sources, positions); }
    }

    /// <summary>Emit the identical byte sequence to a write-only hash sink or an empty staging stream.</summary>
    internal async Task WriteAsync(Stream output, IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        token.ThrowIfCancellationRequested();
        if (!output.CanWrite || _sources.Any(input => ReferenceEquals(input, output)) ||
            output.CanSeek && (output.Length != 0 || output.Position != 0))
            throw new ArgumentException("An empty, separate GGUF destination is required.", nameof(output));
        if (Interlocked.Exchange(ref _writing, 1) != 0)
            throw new InvalidOperationException("The GGUF parts are already in use.");
        try
        {
            CheckLengths();
            long[] positions = _sources.Select(source => source.Position).ToArray();
            try { await CopyAsync(output, progress, token).ConfigureAwait(false); }
            finally { Restore(_sources, positions); }
            CheckLengths();
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("A GGUF tensor was truncated during assembly.", ex);
        }
        finally { Volatile.Write(ref _writing, 0); }
    }

    private async Task CopyAsync(Stream output, IProgress<long>? progress, CancellationToken token)
    {
        long written = 0, lastReport = 0;
        async ValueTask Emit(ReadOnlyMemory<byte> data)
        {
            token.ThrowIfCancellationRequested();
            await output.WriteAsync(data, token).ConfigureAwait(false);
            written = checked(written + data.Length);
            if (written == OutputBytes || written - lastReport >= 1024 * 1024)
            {
                progress?.Report(written);
                lastReport = written;
            }
        }

        var prefix = _plan.Prefix.AsMemory();
        while (prefix.Length > 0)
        {
            int size = Math.Min(prefix.Length, ChunkSize);
            await Emit(prefix[..size]).ConfigureAwait(false);
            prefix = prefix[size..];
        }

        byte[] buffer = new byte[ChunkSize];
        foreach (var weight in _plan.Weights)
        {
            token.ThrowIfCancellationRequested();
            var source = _sources[weight.Part];
            source.Position = weight.Position;
            long left = weight.Bytes;
            while (left > 0)
            {
                token.ThrowIfCancellationRequested();
                int size = (int)Math.Min(left, buffer.Length);
                var chunk = buffer.AsMemory(0, size);
                await source.ReadExactlyAsync(chunk, token).ConfigureAwait(false);
                await Emit(chunk).ConfigureAwait(false);
                left -= size;
            }
            int padding = (int)(-weight.Bytes & (_plan.Alignment - 1));
            if (padding != 0) await Emit(Padding.AsMemory(0, padding)).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (written != OutputBytes || output.CanSeek && (output.Length != written || output.Position != written))
            throw new InvalidDataException("The assembled GGUF size differs from the preview.");
    }

    /// <summary>Fresh standalone validation on the completed readback handle, in addition to the owner's full digest check.</summary>
    internal GgufHeader ValidateOutput(Stream completed, CancellationToken token = default)
    {
        var header = GgufReader.Read(completed, "assembled.gguf", token);
        if (header.FileBytes != OutputBytes || header.Role != GgufRole.Model)
            throw new InvalidDataException("The assembled file does not match the reviewed model.");
        long start = completed.Position;
        try
        {
            completed.Position = 0;
            byte[] buffer = new byte[ChunkSize];
            for (int offset = 0; offset < _plan.Prefix.Length; offset += buffer.Length)
            {
                token.ThrowIfCancellationRequested();
                int size = Math.Min(buffer.Length, _plan.Prefix.Length - offset);
                completed.ReadExactly(buffer.AsSpan(0, size));
                if (!buffer.AsSpan(0, size).SequenceEqual(_plan.Prefix.AsSpan(offset, size)))
                    throw new InvalidDataException("The assembled header differs from the reviewed model.");
            }
            return header;
        }
        finally { completed.Position = start; }
    }

    private void CheckLengths()
    {
        for (int i = 0; i < _sources.Length; i++)
            if (_sources[i].Length != _lengths[i])
                throw new InvalidDataException("The size of a reviewed GGUF part changed.");
    }

    private static void Restore(Stream[] sources, long[] positions)
    {
        for (int i = 0; i < sources.Length; i++) sources[i].Position = positions[i];
    }
}
