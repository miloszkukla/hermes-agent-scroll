using System.Security.Cryptography;
using static Hermes.LocalModels.Tests.GgufFixture;

namespace Hermes.LocalModels.Tests;

public sealed partial class GgufAssemblyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (string Key, object Value)[] Controls(ushort index, int total = 2, ushort count = 2) =>
        [("split.no", index), ("split.count", count), ("split.tensors.count", total)];

    private static byte[] Primary(int total = 2) =>
        Build([("general.architecture", "llama"), .. Controls(0, total)]);

    private static byte[] Next(int total = 2) => Build(Controls(1, total), [new("output.weight", 0, [16])]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HashPreviewAndReadbackMatchTheExpectedFileWithoutChangingInputs(bool metadataOnlyFirst)
    {
        var parts = Split(metadataOnlyFirst);
        var streams = parts.Select(bytes => new MemoryStream(bytes, writable: false) { Position = 5 }).ToArray();
        try
        {
            var set = GgufAssembly.Read(streams, Token);
            Assert.Equal(parts.Length, set.PartCount);
            Assert.Equal(parts.Sum(part => part.Length), set.SourceBytes);
            Assert.Equal(Combined().Length, set.OutputBytes);
            Assert.Equal(2, set.Header.TensorCount);
            Assert.Equal(128, set.Header.TensorBytes);
            Assert.Equal(64, set.Header.EmbeddingTableBytes);
            Assert.Equal("Synthetic split", set.Header.Name);
            Assert.Equal(4, set.Header.Layers.Count);
            Assert.All(streams, stream => Assert.Equal(5, stream.Position));
            Assert.All(streams, stream => Assert.Throws<InvalidDataException>(() => GgufReader.Read(stream, "alias.gguf", Token)));

            using var sink = new HashSink();
            var progress = new List<long>();
            await set.WriteAsync(sink, new Reports(progress.Add), Token);
            Assert.Equal(SHA256.HashData(Combined()), sink.Finish());
            Assert.Equal(set.OutputBytes, Assert.Single(progress));
            using var staged = new MemoryStream();
            await set.WriteAsync(staged, token: Token);
            Assert.Equal(Combined(), staged.ToArray());
            staged.Position = 9;
            Assert.Equal(set.Header.Layers, set.ValidateOutput(staged, Token).Layers);
            Assert.Equal(9, staged.Position);
            Assert.All(streams, stream => Assert.Equal(5, stream.Position));
            Assert.Throws<InvalidDataException>(() => GgufReader.Read(staged, "alias-00001-of-00002.gguf", Token));
        }
        finally { foreach (var stream in streams) stream.Dispose(); }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task PreservesMetadataAndReordersPhysicalRangesUsingDescriptorOrderAndZeroPadding(int version, bool repeated)
    {
        var controls = Controls(0, 3);
        (string Key, object Value)[] metadata = [
            ("general.architecture", "llama"), ("general.alignment", (uint)128),
            ("unknown.vector", new long[] { long.MinValue, 0, 12345 }),
            ("tokenizer.ggml.tokens", new string[] { "é", "猫", "🤖" }), ("odd.type", -19.75d)
        ];
        byte[] left = Build([controls[2], metadata[0], metadata[1], controls[0], .. metadata[2..], controls[1]],
            [new("second", 0, [3], 256), new("first", 2, [32])], version, alignment: 128, dataBytes: 384);
        left.AsSpan(^384).Fill(0xee);
        left.AsSpan(^128..^116).Fill(0x71);
        left.AsSpan(^384..^366).Fill(0x72);

        (string, object)[] duplicate = repeated ? [metadata[3], metadata[1], metadata[2]] : [];
        byte[] right = Build([..Controls(1, 3), ..duplicate], [new("last", 1, [1])],
            version, alignment: repeated ? 128 : 32, dataBytes: 2);
        right.AsSpan(^2).Fill(0x73);
        using var a = new MemoryStream(left);
        using var b = new MemoryStream(right);
        var set = GgufAssembly.Read([a, b], Token);
        using var output = new MemoryStream();
        await set.WriteAsync(output, token: Token);
        var expected = Build(metadata,
            [new("second", 0, [3]), new("first", 2, [32], 128), new("last", 1, [1], 256)],
            version, alignment: 128, dataBytes: 384);
        expected.AsSpan(^384..^372).Fill(0x71);
        expected.AsSpan(^256..^238).Fill(0x72);
        expected.AsSpan(^128..^126).Fill(0x73);
        Assert.Equal(expected, output.ToArray());
        var header = set.ValidateOutput(output, Token);
        Assert.Equal(version, header.Version);
        Assert.Equal(3, header.VocabularySize);
        Assert.Equal(32, header.TensorBytes);
    }

    private sealed class Reports(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    // Reading Position, Length or any output bytes is an error on the pre-approval pass.
    private sealed class HashSink : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public byte[] Finish() => _hash.GetHashAndReset();
        public override bool CanWrite => true;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.InRange(buffer.Length, 1, 65536);
            _hash.AppendData(buffer.Span);
            return ValueTask.CompletedTask;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
