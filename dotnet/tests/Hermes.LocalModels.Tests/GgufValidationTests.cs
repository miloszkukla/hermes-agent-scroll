using System.Buffers.Binary;

namespace Hermes.LocalModels.Tests;

public sealed partial class GgufReaderTests
{
    private static void InvalidField(string key, object value) =>
        Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([("general.architecture", "llama"), (key, value)])));

    private static void InvalidTensor(params GgufFixture.Tensor[] tensors) =>
        Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([("general.architecture", "llama")], tensors)));

    [Fact]
    public void EveryTruncatedPrefixFailsIncludingTheFinalTensorByte()
    {
        var file = GgufFixture.Model();
        for (int i = 0; i < file.Length; i++)
            Assert.Throws<InvalidDataException>(() => Read(file[..i]));
    }

    [Fact]
    public void RejectsWrongMagicUnsupportedVersionAndUntrustedCounts()
    {
        var data = GgufFixture.Model();
        data[0] = 0;
        Assert.Throws<InvalidDataException>(() => Read(data));
        foreach (var version in new[] { 0, 1, 4, 3 << 24, -1 })
            Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([("general.architecture", "llama")], version: version)));
        foreach (int offset in new[] { 8, 16, 24 })
        foreach (ulong count in new[] { 0UL, ulong.MaxValue })
        {
            data = GgufFixture.Model();
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset), count);
            Assert.Throws<InvalidDataException>(() => Read(data));
        }
    }

    [Theory]
    [InlineData("weights.bin")]
    [InlineData("local.gguf.part")]
    [InlineData(".gguf")]
    [InlineData("bad\rname.gguf")]
    [InlineData("demo-00001-of-00002.gguf")]
    [InlineData("demo-2-of-3.GGUF")]
    public void PartialAndSplitFilesAreRejectedByName(string name) =>
        Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Model(), name));

    [Fact]
    public void AShardCannotMasqueradeAsAStandaloneModelByRenamingIt()
    {
        InvalidField("split.count", (ushort)1);
        InvalidField("split.no", (ushort)0);
        InvalidField("split.tensors.count", 876);
    }

    [Fact]
    public void InvalidArchitecturePresentationAndAmbiguousKeysAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([("general.name", "no architecture")])));
        foreach (object value in new object[] { "", 34, "a.b", "bad arch", new string('a', 65) })
            Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([("general.architecture", value)])));
        InvalidField("general.architecture", "repeated");
        InvalidField("general.name", new string('a', 1025));
        InvalidField("general.name", "text\u202ereversed");
        InvalidField("general.name", "\ntext");
        InvalidField("general.type", "unsupported");
        InvalidField("bad key", 0);
        InvalidField(new string('k', 257), 0);
        Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Model(), new string('a', 32768) + "/model.gguf"));
    }

    [Fact]
    public void UnknownFieldsCannotBypassTypeEncodingOrRecursionChecks()
    {
        InvalidField("description", new GgufFixture.Custom(8, w => { w.Write(1UL); w.Write((byte)0xff); }));
        InvalidField("description", new GgufFixture.Custom(8, w => w.Write(ulong.MaxValue)));
        InvalidField("description", new GgufFixture.Custom(8, w =>
        {
            w.Write(16385UL);
            w.Write(new byte[16384]);
            w.Write((byte)0xc2);
        }));
        InvalidField("description", new GgufFixture.Custom(9, w => { w.Write(0u); w.Write(2097153UL); }));
        InvalidField("description", new GgufFixture.Custom(99, _ => { }));
        InvalidField("description", new GgufFixture.Custom(7, w => w.Write((byte)2)));
        InvalidField("description", new GgufFixture.Custom(9, w =>
        {
            for (int i = 0; i < 5; i++) { w.Write(9u); w.Write(1UL); }
            w.Write(4u);
            w.Write(0UL);
        }));
        InvalidField("tokenizer.ggml.tokens", "invalid");
        InvalidField("tokenizer.ggml.tokens", new int[] { 1, 2 });
        InvalidField("tokenizer.ggml.tokens", new GgufFixture.Custom(9, w => { w.Write(8u); w.Write(0UL); }));
    }

    [Fact]
    public void UnsupportedDimensionsAndLayerVectorsDoNotProduceMisleadingEstimates()
    {
        foreach (object value in new object[] { 0, -1, (sbyte)-1, (short)-1, uint.MaxValue, ulong.MaxValue, 42f, true, "64" })
            InvalidField("llama.context_length", value);
        InvalidField("llama.block_count", 8193);
        InvalidField("llama.attention.head_count_kv", 65537);
        InvalidField("llama.attention.key_length", 0);
        InvalidField("llama.embedding_length", 1048577);
        InvalidField("llama.attention.head_count_kv", new[] { 4, 2, 1 });
        InvalidField("llama.attention.head_count", new int[8193]);
        foreach (var (key, value) in new (string, object)[]
        {
            ("attention.head_count_kv", new int[] { 1 }),
            ("attention.head_count", new int[] { 1, -1 }),
            ("attention.sliding_window_pattern", new byte[] { 0, 2 }),
            ("attention.sliding_window_pattern", new[] { true }),
            ("loop.end", 3), ("loop.start", 1), ("loop.count", 2)
        })
            Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([
                ("general.architecture", "test"), ("test.block_count", 2), ($"test.{key}", value)
            ])));
        Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([
            ("general.architecture", "test"), ("test.block_count", 128), ("test.loop.start", 0),
            ("test.loop.end", 128), ("test.loop.count", 513)
        ])));
    }

    [Fact]
    public void RecurrentBlockArithmeticIsChecked()
    {
        Assert.Throws<InvalidDataException>(() => Read(GgufFixture.Build([
            ("general.architecture", "ssm"), ("ssm.ssm.inner_size", 1 << 20), ("ssm.ssm.state_size", 1 << 20),
            ("ssm.ssm.group_count", 1 << 20), ("ssm.ssm.conv_kernel", 1 << 20)
        ], [new("blk.0.ssm_conv1d.weight", 0, [8]), new("blk.1.ssm_conv1d.weight", 0, [8], 32)])));
        InvalidTensor(new GgufFixture.Tensor("blk.bad.ssm_conv1d.weight", 0, [4]));
        InvalidTensor(new GgufFixture.Tensor("blk.ssm_conv1d.weight", 0, [4]));
        InvalidTensor(new GgufFixture.Tensor("blk.8192.ssm_conv1d.weight", 0, [4]));
    }

    [Fact]
    public void UnsupportedTensorTypesRanksShapesOffsetsAndOverlapsAreRejected()
    {
        InvalidTensor();
        InvalidTensor(new("duplicate", 0, [8]), new("duplicate", 0, [8], 32));
        InvalidTensor(new("a", 0, [16]), new("b", 0, [8], 32));
        InvalidTensor(new GgufFixture.Tensor(new string('a', 65), 0, [8]));
        foreach (uint type in new uint[] { 4, 31, 99, uint.MaxValue })
            InvalidTensor(new GgufFixture.Tensor("unknown", type, [16]));
        foreach (ulong[] dimensions in new ulong[][] { [], [0], [1, 2, 3, 4, 5], [ulong.MaxValue], [1UL << 39, 1UL << 39] })
            InvalidTensor(new GgufFixture.Tensor("shape", 0, dimensions));
        InvalidTensor(new GgufFixture.Tensor("row", 2, [16, 2]));
        foreach (ulong offset in new[] { 1UL, 64UL, ulong.MaxValue, (ulong)long.MaxValue - 31 })
            InvalidTensor(new GgufFixture.Tensor("offset", 0, [16], offset));
        foreach (int alignment in new[] { 0, 4, 7, 12, 65536 })
            InvalidField("general.alignment", alignment);
    }
}
