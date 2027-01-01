using System.Text;

namespace Hermes.LocalModels.Tests;

public sealed partial class GgufReaderTests
{
    // This stream has a complete Length but cannot read even one byte of padding or weights.
    private sealed class HeaderOnly(byte[] header, long length, int chunk = int.MaxValue) : Stream
    {
        public int BytesRead { get; private set; }
        public Action? OnRead { get; init; }
        public override long Length => length;
        public override long Position { get; set; } = 7;
        public override bool CanSeek => true;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (Position + buffer.Length > header.Length) throw new InvalidOperationException("Read past header.");
            int size = Math.Min(buffer.Length, chunk);
            header.AsSpan((int)Position, size).CopyTo(buffer);
            Position += size;
            BytesRead += size;
            OnRead?.Invoke();
            return size;
        }
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void HugeWeightsAreNeverReadOrAllocatedEvenOnAShortReadStream()
    {
        const long weights = 512L << 30;
        var prefix = GgufFixture.Build([("general.architecture", "llama")],
            [new("token_embd.weight", 0, [weights / 4])], alignment: 1, dataBytes: 0);
        long total = ((prefix.Length + 31) & ~31) + weights;
        using var stream = new HeaderOnly(prefix, total, chunk: 3);
        Read(GgufFixture.Model());
        long before = GC.GetAllocatedBytesForCurrentThread();
        var header = GgufReader.Read(stream, "large.gguf", TestContext.Current.CancellationToken);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(weights, header.EmbeddingTableBytes);
        Assert.Equal(weights, header.TensorBytes);
        Assert.Equal(total, header.FileBytes);
        Assert.Equal(prefix.Length, stream.BytesRead);
        Assert.Equal(7, stream.Position);
        Assert.InRange(allocated, 0, 1024 * 1024);
    }

    [Fact]
    public void TokenListsAreValidatedWithoutRetainingOrAllocatingTheStrings()
    {
        const int count = 50000;
        var tokens = Enumerable.Repeat("representative token 👋", count).ToArray();
        var data = GgufFixture.Build([("general.architecture", "llama"), ("tokenizer.ggml.tokens", tokens)]);
        Read(GgufFixture.Model());
        long before = GC.GetAllocatedBytesForCurrentThread();
        var header = Read(data);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(count, header.VocabularySize);
        Assert.InRange(allocated, 0, 1024 * 1024);
    }

    [Fact]
    public void AHeaderCannotCrossTheCumulativeByteLimitEvenWithLegalIndividualFields()
    {
        const long stringLength = 16L << 20;
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.DeleteOnClose);
        using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write(1UL);
        writer.Write(4UL);
        for (int i = 0; i < 4; i++)
        {
            var key = Encoding.ASCII.GetBytes("comment." + i);
            writer.Write((ulong)key.Length);
            writer.Write(key);
            writer.Write(8u);
            writer.Write((ulong)stringLength);
            file.Seek(stringLength, SeekOrigin.Current);
        }
        writer.Write((byte)0);
        writer.Flush();
        long original = file.Position;
        Assert.True(original > GgufReader.MaxHeaderBytes);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<InvalidDataException>(() =>
            GgufReader.Read(file, "oversized.gguf", TestContext.Current.CancellationToken));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Contains("64 MiB", error.Message);
        Assert.Equal(original, file.Position);
        Assert.InRange(allocated, 0, 1024 * 1024);
    }

    [Fact]
    public void OversizeFilesAndInvalidStreamsAreRejectedBeforeAnyRead()
    {
        using var large = new HeaderOnly([], GgufReader.MaxFileBytes + 1);
        Assert.Throws<InvalidDataException>(() => GgufReader.Read(large, "oversize.gguf", TestContext.Current.CancellationToken));
        Assert.Equal(0, large.BytesRead);
        Assert.Equal(7, large.Position);
        using var closed = new MemoryStream();
        closed.Close();
        Assert.Throws<ArgumentException>(() => GgufReader.Read(closed, "closed.gguf", TestContext.Current.CancellationToken));
        using var zip = new System.IO.Compression.GZipStream(Stream.Null, System.IO.Compression.CompressionMode.Decompress);
        Assert.Throws<ArgumentException>(() => GgufReader.Read(zip, "nonseekable.gguf", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void FailureAndCancellationRestoreTheOriginalPositionWithoutDisposingTheInput()
    {
        byte[] file = GgufFixture.Model();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stream = new HeaderOnly(file, file.Length, chunk: 2) { OnRead = cancellation.Cancel };
        Assert.Throws<OperationCanceledException>(() => GgufReader.Read(stream, "local.gguf", cancellation.Token));
        Assert.Equal(7, stream.Position);
        Assert.Equal(4, stream.BytesRead);
        Assert.Throws<OperationCanceledException>(() => GgufReader.Read(stream, "local.gguf", cancellation.Token));
        Assert.Equal(4, stream.BytesRead);
        file[0] = 0;
        Assert.Throws<InvalidDataException>(() => GgufReader.Read(stream, "local.gguf", TestContext.Current.CancellationToken));
        Assert.Equal(7, stream.Position);
        Assert.Equal(8, stream.BytesRead);
    }
}
