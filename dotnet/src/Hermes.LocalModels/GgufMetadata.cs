namespace Hermes.LocalModels;

public static partial class GgufReader
{
    private sealed partial class Parser
    {
        private GgufHeader Describe(string leaf, int version, long fileBytes, int tensors, TensorLayout layout)
        {
            int? blocks = Property("block_count", MaxBlocks);
            int? embedding = Property("embedding_length");
            int? heads = HeadCount("attention.head_count", blocks, out _);
            int? kv = HeadCount("attention.head_count_kv", blocks, out var counts);
            int? key = Property("attention.key_length");
            if (key == null && heads > 0 && embedding % heads == 0) key = embedding / heads;
            int? value = Property("attention.value_length") ?? key;
            int? sliding = Property("attention.sliding_window", 1 << 25, allowZero: true);
            int? vision = Number("clip.vision.projection_dim", MaxDimension);
            int? audio = Number("clip.audio.projection_dim", MaxDimension);
            return new GgufHeader
            {
                Version = version, Architecture = _architecture, Name = _name, Role = Role(leaf, vision ?? audio),
                FileBytes = fileBytes, TensorBytes = layout.Bytes, TensorCount = tensors, EmbeddingTableBytes = layout.EmbeddingBytes,
                FileType = _numbers.TryGetValue("general.file_type", out int type) ? type : null,
                ContextLength = Property("context_length", 1 << 25), BlockCount = blocks, EmbeddingLength = embedding,
                HeadCount = heads, KvHeadCount = kv, KeyLength = key, ValueLength = value, SlidingWindow = sliding,
                ProjectionLength = vision ?? audio, VocabularySize = Property("vocab_size", 1 << 22) ?? _tokenCount,
                RecurrentStateBytes = RecurrentBytes(layout.RecurrentCount),
                Layers = Layers(blocks, kv, counts, key, value, sliding)
            };
        }

        private GgufRole Role(string leaf, int? projection)
        {
            if (_type is not ("model" or "adapter" or "mmproj" or "projector" or "mtp" or "mtp_head"))
                throw new InvalidDataException("Unsupported GGUF file role.");
            if (_type == "adapter" || _adapter) return GgufRole.Adapter;
            if (_type is "mmproj" or "projector" || _architecture is "clip" or "mmproj" ||
                projection.HasValue || ProjectorName().IsMatch(leaf))
                return GgufRole.Projector;
            // A standalone inspection has no sibling directory to disambiguate mtp-* filenames.
            if (_type is "mtp" or "mtp_head" || _architecture.EndsWith("_mtp", StringComparison.Ordinal) ||
                leaf.StartsWith("mtp", StringComparison.OrdinalIgnoreCase) && leaf[3] is '-' or '_' or '.')
                return GgufRole.MtpHead;
            return GgufRole.Model;
        }

        private int? Number(string key, int maximum, bool allowZero = false)
        {
            if (!_numbers.TryGetValue(key, out int value)) return null;
            if (value > maximum || value == 0 && !allowZero)
                throw new InvalidDataException("A GGUF metadata dimension is outside its supported range.");
            return value;
        }

        private int? Property(string suffix, int maximum = MaxDimension, bool allowZero = false) =>
            Number(_architecture + "." + suffix, maximum, allowZero);

        private int? HeadCount(string suffix, int? blocks, out int[]? perLayer)
        {
            if (!_arrays.TryGetValue(_architecture + "." + suffix, out perLayer))
                return Property(suffix, MaxHeads, allowZero: true);
            if (perLayer.Length != blocks || perLayer.Any(n => n > MaxHeads))
                throw new InvalidDataException("Invalid GGUF per-layer head counts.");
            return perLayer.Max();
        }

        private long RecurrentBytes(int recurrent)
        {
            int inner = Property("ssm.inner_size", allowZero: true) ?? 0;
            int state = Property("ssm.state_size", allowZero: true) ?? 0;
            int groups = Property("ssm.group_count", allowZero: true) ?? 0;
            int kernel = Property("ssm.conv_kernel", allowZero: true) ?? 0;
            if (recurrent == 0 || inner == 0 || state == 0) return 0;
            long conv = inner + 2L * groups * state;
            return checked(4L * recurrent * ((long)inner * state + Math.Max(0, kernel - 1) * conv));
        }

        private IReadOnlyList<GgufLayer> Layers(int? blocks, int? kv, int[]? counts, int? key, int? value, int? window)
        {
            const string patternKey = "attention.sliding_window_pattern";
            var pattern = _arrays.GetValueOrDefault(_architecture + "." + patternKey);
            if (pattern != null && (pattern.Length != blocks || pattern.Any(n => n is not (0 or 1))))
                throw new InvalidDataException("Invalid GGUF sliding-window pattern.");
            int period = Property(patternKey, MaxBlocks, allowZero: true) ?? 0;
            int interval = Property("full_attention_interval", MaxBlocks, allowZero: true) ?? 0;
            int? slidingKey = Property("attention.key_length_swa") ?? key;
            int? slidingValue = Property("attention.value_length_swa") ?? value;
            int start = Property("loop.start", MaxBlocks, allowZero: true) ?? 0;
            int end = Property("loop.end", MaxBlocks, allowZero: true) ?? 0;
            int passes = Property("loop.count", MaxCacheSlots) ?? 1;
            int slots = (blocks ?? 0) + (passes - 1) * (end - start);
            if ((passes > 1 || start != 0 || end != 0) && (end <= start || !blocks.HasValue || end > blocks || slots > MaxCacheSlots))
                throw new InvalidDataException("Invalid GGUF repeated block range.");
            if (blocks == null || kv == null || kv > 0 && (key == null || value == null)) return [];

            // Explicit vectors take precedence over a hybrid interval. For older Gemma files without a
            // pattern, main estimates the SWA share. An unknown layout is conservatively full attention.
            int Heads(int i) => counts != null ? counts[i] : interval > 1 && (i + 1) % interval != 0 ? 0 : kv.Value;
            int attention = Enumerable.Range(0, blocks.Value).Count(i => Heads(i) > 0);
            int fallback = _architecture switch
            {
                "gemma3" => (int)Math.Round(attention * 5d / 6),
                "gemma2" => (int)Math.Round(attention * .5),
                _ => 0
            };
            bool denseFirst = _architecture is "cohere2moe" or "modern-bert" or "smallthinker" or "laguna";
            bool Sliding(int i, int seen)
            {
                if (window is null or 0) return false;
                if (pattern != null) return pattern[i] == 1;
                return period > 0 ? (denseFirst ? i : i + 1) % period != 0 : seen < fallback;
            }

            var layers = new GgufLayer[slots];
            int seen = 0;
            for (int i = 0; i < blocks.Value; i++)
            {
                int heads = Heads(i);
                bool sliding = heads > 0 && Sliding(i, seen++);
                layers[i] = new(heads, (sliding ? slidingKey : key) ?? 0, (sliding ? slidingValue : value) ?? 0, sliding);
            }
            // Each extra pass adds KV slots, without duplicating weights.
            for (int i = blocks.Value; i < slots; i++) layers[i] = layers[start + (i - blocks.Value) % (end - start)];
            return Array.AsReadOnly(layers);
        }
    }
}
