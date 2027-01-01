using System.Buffers.Binary;
using static Hermes.LocalModels.Tests.GgufFixture;

namespace Hermes.LocalModels.Tests;

public sealed partial class GgufAssemblyTests
{
    [Fact]
    public async Task SeeksPastA64BitGapAndReadsOnlyNamedTensorBytes()
    {
        const long gap = 1L << 34;
        using var left = new MemoryStream(Primary());
        var header = Build(Controls(1), [new("output.weight", 0, [16], gap)], dataBytes: 0);
        long position = header.Length + gap;
        byte[] tensor = Enumerable.Range(1, 64).Select(n => (byte)n).ToArray();
        using var right = new Sparse(position + 64, (0, header), (position, tensor)) { Position = 17 };
        var set = GgufAssembly.Read([left, right], Token);
        Assert.True(right.ReadBytes < 1024);
        Assert.Equal(17, right.Position);
        Assert.Equal(position + 64 + left.Length, set.SourceBytes);
        Assert.True(set.OutputBytes < 1024);
        long read = right.ReadBytes;
        using var output = new MemoryStream();
        await set.WriteAsync(output, token: Token);
        Assert.Equal(read + 64, right.ReadBytes);
        Assert.Equal(17, right.Position);
        Assert.Equal(tensor, output.ToArray()[^64..]);
    }

    [Fact]
    public void AggregateLimitsAreAppliedAcrossPartsBeforeLargeAllocations()
    {
        using var tiny = new Sparse(128);
        using var huge = new Sparse(GgufReader.MaxFileBytes);
        Assert.Throws<InvalidDataException>(() => GgufAssembly.Read([tiny, huge], Token));
        Assert.Equal(0, tiny.ReadBytes + huge.ReadBytes);

        // A pair of valid, 16 MiB zero-filled GGUF strings followed by identical repeated fields.
        // Each header fits the single-file budget, but both together exceed the assembly budget.
        static Sparse Padded(ushort number)
        {
            const int length = 16 * 1024 * 1024;
            var text = new Custom(8, writer => writer.Write((ulong)length));
            var header = Build([("general.architecture", "llama"), .. Controls(number, 1),
                ("first-text", text), ("second-text", text)], [], alignment: 1, dataBytes: 0);
            if (number == 1) BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8, 8), 1);
            int cut = header.AsSpan().IndexOf("second-text"u8) - 8;
            return new Sparse(header.Length + 2 * length, (0, header[..cut]), (cut + length, header[cut..]));
        }
        using var first = Padded(0);
        using var second = Padded(1);
        var error = Assert.Throws<InvalidDataException>(() => GgufAssembly.Read([first, second], Token));
        Assert.Contains("64 MiB", error.Message);
    }

    [Fact]
    public async Task PreviewOfHugeWeightsNeverReadsPayloadAndCancelledCopyIsBounded()
    {
        const long weight = 256L << 30;
        var header = Build(Controls(1), [new("large", 0, [weight / 4])], dataBytes: 0);
        using var first = new MemoryStream(Primary()) { Position = 1 };
        using var second = new Sparse(header.Length + weight, (0, header)) { Position = 2 };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var set = GgufAssembly.Read([first, second], Token);
        Assert.Equal(weight + 64, set.Header.TensorBytes);
        Assert.True(second.ReadBytes < 1024);
        using var sink = new HashSink();
        var reports = new List<long>();
        var progress = new Reports(bytes => { reports.Add(bytes); cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => set.WriteAsync(sink, progress, cancel.Token));
        Assert.InRange(Assert.Single(reports), 1 << 20, (1 << 20) + 65535);
        Assert.True(second.ReadBytes < 2 << 20);
        Assert.Equal(1, first.Position);
        Assert.Equal(2, second.Position);
        Assert.ThrowsAny<OperationCanceledException>(() => GgufAssembly.Read([first, second], cancel.Token));
    }

    [Fact]
    public async Task RefusesOverlappingCopiesNonemptyDestinationsAndChangedSourceSizes()
    {
        using var first = new MemoryStream(Primary());
        using var second = new MemoryStream(Next());
        var set = GgufAssembly.Read([first, second], Token);
        using var existing = new MemoryStream([1, 2]);
        await Assert.ThrowsAsync<ArgumentException>(() => set.WriteAsync(existing, token: Token));
        Assert.Equal(new byte[] { 1, 2 }, existing.ToArray());
        using var sink = new HashSink();
        using var other = new MemoryStream();
        Task? concurrent = null;
        var progress = new Reports(_ => concurrent = set.WriteAsync(other, token: Token));
        await set.WriteAsync(sink, progress, Token);
        Assert.NotNull(concurrent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => concurrent);
        Assert.Equal(0, other.Length);
        second.SetLength(second.Length - 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => set.WriteAsync(other, token: Token));
        Assert.Equal(0, other.Length);
    }

    [Fact]
    public void ReadbackRejectsStructurallyValidSubstitutionAndTrailingBytes()
    {
        var input = Split();
        using var first = new MemoryStream(input[0]);
        using var second = new MemoryStream(input[1]);
        var set = GgufAssembly.Read([first, second], Token);
        var altered = Combined();
        altered[altered.AsSpan().IndexOf("Synthetic split"u8)] = (byte)'X';
        using var changed = new MemoryStream(altered) { Position = 7 };
        Assert.Equal("Xynthetic split", GgufReader.Read(changed, "plain.gguf", Token).Name);
        Assert.Throws<InvalidDataException>(() => set.ValidateOutput(changed, Token));
        Assert.Equal(7, changed.Position);
        using var appended = new MemoryStream([.. Combined(), 0]);
        Assert.Throws<InvalidDataException>(() => set.ValidateOutput(appended, Token));
        using var truncated = new MemoryStream(Combined()[..^1]);
        Assert.Throws<InvalidDataException>(() => set.ValidateOutput(truncated, Token));
    }

    private sealed class Sparse(long length, params (long Offset, byte[] Data)[] segments) : Stream
    {
        public long ReadBytes { get; private set; }
        public override long Position { get; set; }
        public override long Length => length;
        public override bool CanSeek => true;
        public override bool CanRead => true;
        public override bool CanWrite => false;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length > 65536) throw new InvalidOperationException("Request exceeded bounded read size.");
            int size = (int)Math.Min(buffer.Length, length - Position);
            buffer[..size].Clear();
            foreach (var (offset, data) in segments)
            {
                long start = Math.Max(offset, Position);
                long end = Math.Min(offset + data.Length, Position + size);
                if (start < end)
                    data.AsSpan((int)(start - offset), (int)(end - start)).CopyTo(buffer[(int)(start - Position)..]);
            }
            Position += size;
            ReadBytes += size;
            return size;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
