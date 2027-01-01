using System.Globalization;

namespace Hermes.LocalModels;

public static partial class GgufReader
{
    private readonly record struct TensorLayout(long Bytes, long EmbeddingBytes, int RecurrentCount);

    private sealed partial class Parser
    {
        private TensorLayout ReadTensors(int count, List<SplitTensor>? locations = null)
        {
            int alignment = _numbers.GetValueOrDefault("general.alignment", 32);
            if (alignment is < 8 or > MaxAlignment || (alignment & (alignment - 1)) != 0)
                throw new InvalidDataException("Unsupported GGUF tensor alignment.");

            var names = new HashSet<string>(StringComparer.Ordinal);
            var ranges = new List<(long Start, long End)>();
            var recurrent = new HashSet<int>();
            long bytes = 0, embedding = 0;
            for (int i = 0; i < count; i++)
            {
                string name = Identifier(64);
                if (!names.Add(name)) throw new InvalidDataException("Duplicate GGUF tensor name.");
                uint dimensions = U32();
                if (dimensions is < 1 or > 4) throw new InvalidDataException("Unsupported GGUF tensor rank.");
                long first = 0, elements = 1;
                for (int d = 0; d < dimensions; d++)
                {
                    long size = checked((long)U64());
                    if (size is < 1 or > MaxFileBytes) throw new InvalidDataException("Invalid GGUF tensor dimension.");
                    if (d == 0) first = size;
                    elements = checked(elements * size);
                }
                var (blockBytes, blockElements) = TensorBlock(U32());
                long offset = checked((long)U64());
                // Quantized blocks must fit each row, even when the element total is divisible.
                if (first % blockElements != 0 || offset % alignment != 0)
                    throw new InvalidDataException("Misaligned GGUF tensor or quantization block.");
                long sizeBytes = checked(elements / blockElements * blockBytes);
                long end = checked(offset + sizeBytes);
                if (end > length) throw new InvalidDataException("A GGUF tensor exceeds the file.");
                ranges.Add((offset, end));
                locations?.Add(new(_position - sizeof(ulong), offset, sizeBytes));
                bytes = checked(bytes + sizeBytes);
                if (name == "token_embd.weight") embedding = sizeBytes;
                if (name.EndsWith(".lora_a", StringComparison.Ordinal) || name.EndsWith(".lora_b", StringComparison.Ordinal))
                    _adapter = true;
                const string prefix = "blk.", suffix = ".ssm_conv1d.weight";
                if (name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(suffix, StringComparison.Ordinal))
                {
                    if (name.Length <= prefix.Length + suffix.Length ||
                        !int.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length),
                            NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                        index >= _numbers.GetValueOrDefault(_architecture + ".block_count", MaxBlocks))
                        throw new InvalidDataException("Invalid GGUF recurrent block index.");
                    recurrent.Add(index);
                }
            }

            // GGUF offsets are relative to the aligned end of the descriptor table, not the file start.
            // Sorting the bounded list also checks writers that emit descriptors in a different order.
            long dataStart = (_position + alignment - 1) & ~(alignment - 1);
            ranges.Sort();
            long previous = 0;
            foreach (var range in ranges)
            {
                if (range.Start < previous || range.End > length - dataStart)
                    throw new InvalidDataException("GGUF tensors overlap or their data is truncated.");
                previous = range.End;
            }
            return new(bytes, embedding, recurrent.Count);
        }
    }

    // GGML bytes and elements per block, matching main's local_runtime/gguf.py.
    private static (int Bytes, int Elements) TensorBlock(uint type) => type switch
    {
        0 => (4, 1), 1 => (2, 1), 2 => (18, 32), 3 => (20, 32),
        6 => (22, 32), 7 => (24, 32), 8 => (34, 32), 9 => (36, 32),
        10 => (84, 256), 11 => (110, 256), 12 => (144, 256), 13 => (176, 256),
        14 => (210, 256), 15 => (292, 256), 16 => (66, 256), 17 => (74, 256),
        18 => (98, 256), 19 => (50, 256), 20 => (18, 32), 21 => (110, 256),
        22 => (82, 256), 23 => (136, 256), 24 => (1, 1), 25 => (2, 1),
        26 => (4, 1), 27 => (8, 1), 28 => (8, 1), 29 => (56, 256), 30 => (2, 1),
        39 => (17, 32), 40 => (36, 64), 41 => (18, 128), 42 => (18, 64),
        _ => throw new InvalidDataException("Unsupported GGML tensor type.")
    };
}
