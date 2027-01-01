namespace Hermes.LocalModels.Tests;

public sealed partial class GgufReaderTests
{
    private static GgufHeader Read(byte[] data, string fileName = "model.gguf")
    {
        using var stream = new MemoryStream(data, writable: false);
        stream.Position = Math.Min(data.Length, 5);
        var header = GgufReader.Read(stream, fileName, TestContext.Current.CancellationToken);
        Assert.True(stream.CanRead);
        Assert.Equal(5, stream.Position);
        return header;
    }

    [Fact]
    public void DenseModelUsesEmbeddingWidthAndHeadsToInferTheKeyAndValueDimensions()
    {
        var file = GgufFixture.Model(name: "文字 🔎");
        var header = Read(file, "sample.GGUF");
        Assert.Equal(GgufRole.Model, header.Role);
        Assert.Equal(3, header.Version);
        Assert.Equal("llama", header.Architecture);
        Assert.Equal("文字 🔎", header.Name);
        Assert.Equal(file.Length, header.FileBytes);
        Assert.Equal(64, header.TensorBytes);
        Assert.Equal(64, header.EmbeddingTableBytes);
        Assert.Equal(1, header.TensorCount);
        Assert.Equal(4096, header.ContextLength);
        Assert.Equal(4, header.BlockCount);
        Assert.Equal(512, header.EmbeddingLength);
        Assert.Equal(8, header.HeadCount);
        Assert.Equal(2, header.KvHeadCount);
        Assert.Equal(64, header.KeyLength);
        Assert.Equal(64, header.ValueLength);
        Assert.Null(header.SlidingWindow);
        Assert.Null(header.ProjectionLength);
        Assert.Null(header.VocabularySize);
        Assert.Null(header.FileType);
        Assert.Equal(4, header.Layers.Count);
        Assert.All(header.Layers, layer => Assert.Equal(new GgufLayer(2, 64, 64, false), layer));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void MetadataOrderNumericWidthsAndIgnoredArraysDoNotAffectTheLayout(int version)
    {
        var template = new string('a', 2047) + "📎" + new string('b', 32000);
        var file = GgufFixture.Build([
            ("test.block_count", (byte)3), ("test.context_length", (ulong)100000),
            ("test.embedding_length", (ushort)256), ("test.attention.head_count", (sbyte)8),
            ("test.attention.head_count_kv", (short)2), ("test.attention.key_length", 16L),
            ("test.attention.value_length", 20u), ("general.file_type", (uint)15),
            ("general.alignment", (uint)64), ("tokenizer.ggml.tokens", new[] { "one", "two", "three" }),
            ("tokenizer.chat_template", template), ("test.ignored", new object[] { new[] { 1, 2 }, new[] { 3, 4 } }),
            ("misc.bool", true), ("misc.float", 3.14f), ("misc.double", 4d), ("misc.bytes", new byte[16385]),
            ("other.context_length", 12), ("general.architecture", "test")
        ], version: version, alignment: 64);
        var header = Read(file);
        Assert.Equal(version, header.Version);
        Assert.Equal("test", header.Architecture);
        Assert.Equal(100000, header.ContextLength);
        Assert.Equal(256, header.EmbeddingLength);
        Assert.Equal(3, header.VocabularySize);
        Assert.Equal(15, header.FileType);
        Assert.Equal(8, header.HeadCount);
        Assert.Equal(3, header.Layers.Count);
        Assert.All(header.Layers, layer => Assert.Equal(new GgufLayer(2, 16, 20, false), layer));
        Assert.DoesNotContain("tokenizer", header.ToString());
    }

    [Fact]
    public void IncompleteAttentionMetadataDoesNotFabricateAZeroCostCache()
    {
        var header = Read(GgufFixture.Build([
            ("general.architecture", "future"), ("future.block_count", 8),
            ("future.vocab_size", 333), ("tokenizer.ggml.tokens", new[] { "a", "b" })
        ]));
        Assert.Null(header.ContextLength);
        Assert.Null(header.HeadCount);
        Assert.Null(header.KvHeadCount);
        Assert.Null(header.Name);
        Assert.Null(header.KeyLength);
        Assert.Empty(header.Layers);
        Assert.Equal(333, header.VocabularySize);
    }

    [Theory]
    [InlineData("mmproj-F16.gguf", GgufRole.Projector)]
    [InlineData("x/Y.MMProj_Q8.GGUF", GgufRole.Projector)]
    [InlineData(@"c:\models\mtp-Hybrid-Q8.gguf", GgufRole.MtpHead)]
    [InlineData("MTP_model.gguf", GgufRole.MtpHead)]
    [InlineData("notmmproj.gguf", GgufRole.Model)]
    [InlineData("upstream-mtp-model.gguf", GgufRole.Model)]
    public void FileRolesDoNotRequireDirectoryEnumeration(string name, GgufRole expected) =>
        Assert.Equal(expected, Read(GgufFixture.Model(), name).Role);

    [Fact]
    public void CompanionMetadataSurvivesRenamingAndProjectorsExposeTheirTargetWidth()
    {
        foreach (string modality in new[] { "vision", "audio" })
        {
            var header = Read(GgufFixture.Build([
                ("general.architecture", "clip"), ($"clip.{modality}.projection_dim", 4096),
                ($"clip.{modality}.embedding_length", 1152)
            ]));
            Assert.Equal(GgufRole.Projector, header.Role);
            Assert.Equal(4096, header.ProjectionLength);
        }
        Assert.Equal(GgufRole.Projector, Read(GgufFixture.Model("clip")).Role);
        Assert.Equal(GgufRole.MtpHead, Read(GgufFixture.Model("qwen_mtp")).Role);
        Assert.Equal(GgufRole.Adapter, Read(GgufFixture.Build([
            ("general.architecture", "llama"), ("general.type", "adapter")
        ])).Role);
        Assert.Equal(GgufRole.Adapter, Read(GgufFixture.Build([
            ("general.architecture", "llama"), ("adapter.type", "lora")
        ])).Role);
        Assert.Equal(GgufRole.Adapter, Read(GgufFixture.Build([("general.architecture", "llama")],
            [new("blk.0.attn.weight.lora_a", 1, [4, 8])])).Role);
    }

    [Fact]
    public void HybridKvAndConvolutionStateFollowTheDeclaredBlockIndices()
    {
        var header = Read(GgufFixture.Build([
            ("general.architecture", "qwen35"), ("qwen35.block_count", 8),
            ("qwen35.attention.head_count_kv", 2), ("qwen35.full_attention_interval", 4),
            ("qwen35.attention.key_length", 128), ("qwen35.ssm.inner_size", 6144),
            ("qwen35.ssm.state_size", 128), ("qwen35.ssm.conv_kernel", 4), ("qwen35.ssm.group_count", 16)
        ], [new("blk.0.ssm_conv1d.weight", 1, [8], 64), new("blk.1.ffn_norm.weight", 1, [8]),
            new("blk.2.ssm_conv1d.weight", 1, [8], 32)], dataBytes: 80));
        Assert.Equal([0, 0, 0, 2, 0, 0, 0, 2], header.Layers.Select(x => x.KvHeadCount));
        Assert.Equal(2L * 4 * (6144 * 128 + 3 * (6144 + 2 * 16 * 128)), header.RecurrentStateBytes);
        Assert.Equal(48, header.TensorBytes);
        Assert.Equal(0, header.EmbeddingTableBytes);
        Assert.Equal(3, header.TensorCount);
    }

    [Fact]
    public void ExplicitPerLayerArraysTakePrecedenceOverIntervalsAndArchitectureDefaults()
    {
        var header = Read(GgufFixture.Build([
            ("general.architecture", "gemma3"), ("gemma3.block_count", 4),
            ("gemma3.attention.head_count", new uint[] { 0, 4, 4, 8 }),
            ("gemma3.attention.head_count_kv", new ushort[] { 0, 1, 2, 4 }),
            ("gemma3.full_attention_interval", 4), ("gemma3.attention.sliding_window", 1024),
            ("gemma3.attention.sliding_window_pattern", new byte[] { 1, 1, 0, 0 }),
            ("gemma3.attention.key_length", 512), ("gemma3.attention.value_length", 384),
            ("gemma3.attention.key_length_swa", 256), ("gemma3.attention.value_length_swa", 128)
        ]));
        Assert.Equal(8, header.HeadCount);
        Assert.Equal(4, header.KvHeadCount);
        Assert.Equal(1024, header.SlidingWindow);
        Assert.Equal([0, 1, 2, 4], header.Layers.Select(l => l.KvHeadCount));
        Assert.Equal([false, true, false, false], header.Layers.Select(l => l.Sliding));
        Assert.Equal(new GgufLayer(1, 256, 128, true), header.Layers[1]);
        Assert.Equal(new GgufLayer(2, 512, 384, false), header.Layers[2]);
    }

    [Theory]
    [InlineData("gemma4", 4, "SSSFSSSF")]
    [InlineData("laguna", 4, "FSSSFSSS")]
    [InlineData("gemma3", 0, "SSSSSSSF")]
    [InlineData("gemma2", 0, "SSSSFFFF")]
    [InlineData("unknown", 0, "FFFFFFFF")]
    public void SlidingWindowPeriodsAndFallbacksMatchTheArchitecture(string architecture, int period, string pattern)
    {
        var header = Read(GgufFixture.Build([
            ("general.architecture", architecture), ($"{architecture}.block_count", 8),
            ($"{architecture}.attention.head_count_kv", 2), ($"{architecture}.attention.key_length", 128),
            ($"{architecture}.attention.sliding_window", 2048), ($"{architecture}.attention.sliding_window_pattern", period)
        ]));
        Assert.Equal(pattern, string.Concat(header.Layers.Select(l => l.Sliding ? "S" : "F")));
    }

    [Fact]
    public void RepeatedBlocksReuseWeightsButHaveSeparateCacheSlots()
    {
        const string arch = "inkling2_loop";
        var header = Read(GgufFixture.Build([
            ("general.architecture", arch), ($"{arch}.block_count", 24), ($"{arch}.loop.start", 6),
            ($"{arch}.loop.end", 18), ($"{arch}.loop.count", 3), ($"{arch}.attention.head_count_kv", 8),
            ($"{arch}.attention.key_length", 128), ($"{arch}.attention.sliding_window", 1024),
            ($"{arch}.attention.sliding_window_pattern", Enumerable.Range(1, 24).Select(i => i % 6 != 0).ToArray())
        ]));
        Assert.Equal(24, header.BlockCount);
        Assert.Equal(48, header.Layers.Count);
        Assert.Equal(40, header.Layers.Count(l => l.Sliding));
        Assert.Equal(64, header.TensorBytes);
    }

    [Theory]
    [InlineData(0, 1, 4)]
    [InlineData(1, 1, 2)]
    [InlineData(2, 32, 18)]
    [InlineData(8, 32, 34)]
    [InlineData(12, 256, 144)]
    [InlineData(14, 256, 210)]
    [InlineData(18, 256, 98)]
    [InlineData(29, 256, 56)]
    [InlineData(30, 1, 2)]
    [InlineData(39, 32, 17)]
    [InlineData(40, 64, 36)]
    [InlineData(41, 128, 18)]
    [InlineData(42, 64, 18)]
    public void TensorWidthsAreComputedInCompleteQuantizationBlocks(int type, int elements, int bytes)
    {
        var file = GgufFixture.Build([("general.architecture", "example")],
            [new("token_embd.weight", (uint)type, [(ulong)elements, 2])], dataBytes: 2 * bytes);
        var header = Read(file);
        Assert.Equal(2 * bytes, header.TensorBytes);
        Assert.Equal(header.TensorBytes, header.EmbeddingTableBytes);
        Assert.Throws<InvalidDataException>(() => Read(file[..^1]));
    }
}
