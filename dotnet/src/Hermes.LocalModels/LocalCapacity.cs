namespace Hermes.LocalModels;

public enum LocalFitState { Unknown, LikelyFits, TooLarge, UnsupportedContext }

/// <summary>One CPU and memory observation. A missing reading is distinct from zero available RAM.</summary>
public sealed record LocalHardware(string Architecture, int LogicalProcessors, long? TotalBytes,
    long? AvailableBytes, string Source)
{
    // Reserve 20% of currently available memory for other applications and allocation variance.
    public long? BudgetBytes => TotalBytes is > 0 && AvailableBytes is >= 0 && AvailableBytes <= TotalBytes
        ? (long)(AvailableBytes.Value * 0.8m) : null;
}

/// <summary>Advisory cost of one CPU sequence. SuggestedContext is an optional starting point.</summary>
public sealed record LocalModelFit(LocalFitState State, int Context, int? SuggestedContext, long WeightsBytes,
    long? CacheBytes, long OverheadBytes, long? RequiredBytes, long? BudgetBytes, string Detail);

public static partial class LocalCapacity
{
    public const int MinimumContext = 4096;
    public const int PreferredContext = 8192;
    public const int MaximumContext = 131_072;
    const long RuntimeBytes = 1536L << 20;
    const int Microbatch = 512;
    const int AssumedVocabulary = 262_144;
    const long RecurrentLayerBytes = 4L << 20;

    readonly record struct Cache(long Full, long Sliding, int Window, long Recurrent)
    {
        internal long Bytes(int context) => checked(Full * context + Sliding * Math.Min(Window, context) + Recurrent);
    }

    static Cache? CacheLayout(GgufHeader header)
    {
        if (header.Layers is not { Count: > 0 and <= 65_536 } layers || header.RecurrentStateBytes < 0 ||
            header.BlockCount is <= 0 or > 8192 || header.BlockCount > layers.Count) return null;
        long full = 0, sliding = 0, recurrent = 0;
        int window = header.SlidingWindow.GetValueOrDefault();
        foreach (var layer in layers)
        {
            if (layer == null || layer.KvHeadCount is < 0 or > 65_536) return null;
            if (layer.KvHeadCount == 0)
            {
                recurrent += RecurrentLayerBytes;
                continue;
            }
            if (layer.KeyLength is <= 0 or > 1_048_576 || layer.ValueLength is <= 0 or > 1_048_576)
                return null;
            // Count both K and V in f16, even for quantized weights. The layer list
            // includes every extra cache slot of a repeated block.
            long bytes = 2L * layer.KvHeadCount * (layer.KeyLength + layer.ValueLength);
            if (layer.Sliding && window > 0) sliding = checked(sliding + bytes);
            else full = checked(full + bytes);
        }
        return new(full, sliding, Math.Max(0, window), Math.Max(recurrent, header.RecurrentStateBytes));
    }

    /// <summary>
    /// Estimate one CPU model with an optional projector. Assumes resident weights, f16 KV,
    /// no speculative decoding and a microbatch of 512. The runtime can reserve additional buffers.
    /// An unsupported requested context is never silently replaced by the suggested context.
    /// </summary>
    public static LocalModelFit Estimate(GgufHeader header, LocalHardware hardware, int context = PreferredContext,
        long projectorBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentOutOfRangeException.ThrowIfNegative(projectorBytes);
        var budget = hardware.BudgetBytes;
        long weights = 0;
        long overhead = RuntimeBytes;
        LocalModelFit Unknown(string detail) =>
            new(LocalFitState.Unknown, context, null, weights, null, overhead, null, budget, detail);

        if (header.Role != GgufRole.Model)
            return Unknown("Select a primary GGUF model to estimate CPU memory.");
        if (header.FileBytes <= 0 || header.TensorBytes < 0 || header.TensorBytes > header.FileBytes ||
            header.VocabularySize < 0)
            return Unknown("The GGUF size or vocabulary is invalid.");
        try
        {
            weights = checked(header.FileBytes + projectorBytes);
            int vocab = header.VocabularySize is > 0 ? header.VocabularySize.Value : AssumedVocabulary;
            long buffers = RuntimeBytes + Microbatch * 4L * vocab;
            // QSA on qwen4exp also reserves compute buffers proportional to the context.
            long perToken = header.Architecture == "qwen4exp" ? 46L * Microbatch : 0;
            overhead = buffers;
            var layout = CacheLayout(header);
            bool Fits(int candidate) => header.ContextLength >= candidate && layout is { } cache && budget.HasValue &&
                checked(weights + buffers + perToken * candidate + cache.Bytes(candidate)) <= budget;
            int? suggested = context >= PreferredContext && Fits(PreferredContext) ? PreferredContext :
                Fits(MinimumContext) ? MinimumContext : null;
            if (context is < MinimumContext or > MaximumContext || header.ContextLength is > 0 && context > header.ContextLength)
                return new(LocalFitState.UnsupportedContext, context, suggested, weights, null, overhead, null, budget,
                    context is < MinimumContext or > MaximumContext
                        ? "Choose a context from 4,096 to 131,072 tokens for this host."
                        : "The requested context exceeds the model's declared context length.");
            overhead += perToken * context;
            // Missing layer geometry makes the cache unknown. Known weights and
            // buffers can still rule out a launch without relying on a guessed vocabulary.
            long knownBuffers = header.VocabularySize is > 0 ? overhead : RuntimeBytes + perToken * context;
            if (layout == null && weights > budget - knownBuffers)
                return new(LocalFitState.TooLarge, context, null, weights, null, overhead, null, budget,
                    "The model and runtime exceed the RAM budget even before adding the unknown cache.");
            if (layout == null)
                return Unknown("The GGUF lacks a complete attention layout for estimating cache memory.");
            long cacheBytes = layout.Value.Bytes(context);
            long required = checked(weights + cacheBytes + overhead);
            var (state, detail) = (header.ContextLength, budget) switch
            {
                (_, null) => (LocalFitState.Unknown, "Available RAM could not be verified."),
                (_, var available) when required > available =>
                    (LocalFitState.TooLarge, "The CPU estimate exceeds 80% of currently available RAM."),
                (null or <= 0, _) => (LocalFitState.Unknown, "The model's trained context length is unknown."),
                _ => (LocalFitState.LikelyFits, "One CPU sequence appears to fit. Actual memory use can vary.")
            };
            if (header.VocabularySize is null or 0) detail += " Assumes 262,144 vocabulary entries.";
            return new(state, context, suggested, weights, cacheBytes, overhead, required, budget, detail);
        }
        catch (OverflowException)
        {
            return new(LocalFitState.TooLarge, context, null, weights, null, overhead, null, budget,
                "The declared model size exceeds the supported memory calculation range.");
        }
    }
}
