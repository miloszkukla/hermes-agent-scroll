namespace Hermes.LocalModels;

public enum GgufRole { Model, Projector, MtpHead, Adapter }

/// <summary>One attention cache slot. A zero KV head count denotes a non-attention block.</summary>
public sealed record GgufLayer(int KvHeadCount, int KeyLength, int ValueLength, bool Sliding);

/// <summary>Validated GGUF metadata. Unknown dimensions are absent. No weights or tokenizer strings are retained.</summary>
public sealed record GgufHeader
{
    public GgufRole Role { get; init; }
    public int Version { get; init; }
    public string Architecture { get; init; } = "";
    public string? Name { get; init; }
    public long FileBytes { get; init; }
    public long TensorBytes { get; init; }
    public long EmbeddingTableBytes { get; init; }
    public int TensorCount { get; init; }
    public int? FileType { get; init; }
    public int? ContextLength { get; init; }
    public int? BlockCount { get; init; }
    public int? EmbeddingLength { get; init; }
    public int? HeadCount { get; init; }
    public int? KvHeadCount { get; init; }
    public int? KeyLength { get; init; }
    public int? ValueLength { get; init; }
    public int? SlidingWindow { get; init; }
    public int? ProjectionLength { get; init; }
    public int? VocabularySize { get; init; }
    public long RecurrentStateBytes { get; init; }

    /// <summary>Includes additional cache slots for repeated blocks. Empty if the file lacks a complete layout.</summary>
    public IReadOnlyList<GgufLayer> Layers { get; init; } = [];
}
