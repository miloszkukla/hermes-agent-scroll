using System.Buffers.Binary;

namespace Hermes.LocalModels;

public static partial class GgufReader
{
    internal readonly record struct Weight(int Part, long Position, long Bytes);
    internal sealed record SplitPlan(byte[] Prefix, Weight[] Weights, int Alignment, long Length);

    private readonly record struct SplitTensor(int OffsetField, long Offset, long Bytes);
    private readonly record struct MetadataRange(int Start, int Value, int End);
    private sealed record Part(Stream Source, uint Version, int Total, int Alignment, int Descriptors, int HeaderEnd,
        int DataStart, Dictionary<string, MetadataRange> Metadata, List<SplitTensor> Tensors);

    private static long Aligned(long size, int alignment) => checked(size + alignment - 1) & ~(alignment - 1L);

    // Keep split controls out of the public, single-file reader. Shards use its metadata types, array
    // budgets, dimension checks, quantization rules and overlapping-range checks before any data is copied.
    private sealed partial class Parser
    {
        public Part ReadPart(int index, int count, int tensorsLeft, Part? first)
        {
            if (!Take(4).SequenceEqual("GGUF"u8)) throw new InvalidDataException("Missing split GGUF signature.");
            uint version = U32();
            if (version is not (2 or 3) || first != null && first.Version != version)
                throw new InvalidDataException("All parts must use the same little-endian GGUF v2 or v3 format.");
            int tensors = Count(tensorsLeft), fields = Count(16384 + 3);
            if (first != null && tensors == 0) throw new InvalidDataException("Only the first GGUF part can be metadata only.");
            Require(33L * tensors + 14L * fields);

            int number = -1, parts = -1, total = -1;
            var metadata = new Dictionary<string, MetadataRange>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            byte[]? comparison = null;
            for (int i = 0; i < fields; i++)
            {
                int start = _position;
                string key = Identifier(256);
                if (!keys.Add(key)) throw new InvalidDataException("A GGUF metadata key is duplicated.");
                int value = _position;
                if (key.StartsWith("split.", StringComparison.OrdinalIgnoreCase))
                {
                    uint type = U32();
                    switch (key)
                    {
                        case "split.no" when type == 2: number = Integer(type); break;
                        case "split.count" when type == 2: parts = Integer(type); break;
                        case "split.tensors.count" when type == 5: total = Integer(type); break;
                        default: throw new InvalidDataException("Unknown or incorrectly typed GGUF split field.");
                    }
                }
                else if (first == null)
                {
                    Field(key, U32());
                    metadata.Add(key, new(start, value, _position));
                }
                else
                {
                    // llama.cpp normally writes just the three controls. An exact repeated field is
                    // harmless. Never silently choose between two architectures, tokenizers or names.
                    if (!first.Metadata.TryGetValue(key, out var original))
                        throw new InvalidDataException("New metadata is only allowed in the first GGUF part.");
                    CheckRepeated(first.Source, original, comparison ??= new byte[_scratch.Length]);
                    if (key == "general.alignment") _numbers.Add(key, first.Alignment);
                }
            }

            if (number != index || parts != count || total is < 1 or > MaxTensors || first != null && total != first.Total)
                throw new InvalidDataException("The GGUF part numbers, part count or total tensor count do not match.");
            if (first == null && _architecture.Length == 0)
                throw new InvalidDataException("The first GGUF part must contain model metadata.");
            int descriptors = _position;
            var locations = new List<SplitTensor>(tensors);
            ReadTensors(tensors, locations);
            int alignment = _numbers.GetValueOrDefault("general.alignment", 32);
            int dataStart = checked((int)Aligned(_position, alignment));
            long end = locations.Count == 0 ? _position :
                checked(dataStart + locations.Max(item => item.Offset + item.Bytes));
            if (length > Aligned(end, alignment))
                throw new InvalidDataException("Unexpected trailing data in a GGUF part.");
            return new(stream, version, total, alignment, descriptors, _position, dataStart, metadata, locations);
        }

        private void CheckRepeated(Stream first, MetadataRange original, byte[] comparison)
        {
            first.Position = original.Value;
            int left = original.End - original.Value;
            while (left > 0)
            {
                int size = Math.Min(comparison.Length, left);
                var actual = Take(size);
                first.ReadExactly(comparison.AsSpan(0, size));
                if (!actual.SequenceEqual(comparison.AsSpan(0, size)))
                    throw new InvalidDataException("Repeated GGUF metadata differs from the first part.");
                left -= size;
            }
        }
    }

    internal static SplitPlan ReadSplitPlan(Stream[] sources, CancellationToken token)
    {
        var parts = new List<Part>(sources.Length);
        int headersLeft = MaxHeaderBytes, tensorsLeft = MaxTensors;
        foreach (var stream in sources)
        {
            token.ThrowIfCancellationRequested();
            stream.Position = 0;
            var part = new Parser(stream, stream.Length, token, headersLeft)
                .ReadPart(parts.Count, sources.Length, tensorsLeft, parts.FirstOrDefault());
            headersLeft -= part.DataStart;
            if (headersLeft < 0) throw new InvalidDataException("The GGUF part headers exceed 64 MiB in total.");
            if (parts.Count == 0) tensorsLeft = part.Total;
            tensorsLeft -= part.Tensors.Count;
            if (tensorsLeft < 0) throw new InvalidDataException("Too many tensors in the GGUF parts.");
            parts.Add(part);
        }
        if (tensorsLeft != 0) throw new InvalidDataException("The GGUF parts are missing declared tensors.");

        var first = parts[0];
        int tableSize = parts.Sum(p => p.HeaderEnd - p.Descriptors);
        int metadataSize = first.Metadata.Values.Sum(m => m.End - m.Start);
        long headerBytes = Aligned(24 + metadataSize + tableSize, first.Alignment);
        if (headerBytes > MaxHeaderBytes) throw new InvalidDataException("The assembled header exceeds 64 MiB.");
        byte[] prefix = new byte[(int)headerBytes];
        "GGUF"u8.CopyTo(prefix);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(4), first.Version);
        BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(8), (ulong)first.Total);
        BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(16), (ulong)first.Metadata.Count);

        // Preserve the exact encoding and ordering of non-split metadata, including arbitrary arrays.
        int next = 24;
        foreach (var range in first.Metadata.Values.OrderBy(field => field.Start))
        {
            int length = range.End - range.Start;
            ReadRange(first.Source, range.Start, prefix.AsSpan(next, length), token);
            next += length;
        }

        var weights = new Weight[first.Total];
        int weight = 0;
        long outputOffset = 0;
        for (int index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            int length = part.HeaderEnd - part.Descriptors;
            ReadRange(part.Source, part.Descriptors, prefix.AsSpan(next, length), token);
            foreach (var tensor in part.Tensors)
            {
                token.ThrowIfCancellationRequested();
                int at = next + tensor.OffsetField - part.Descriptors;
                BinaryPrimitives.WriteUInt64LittleEndian(prefix.AsSpan(at), checked((ulong)outputOffset));
                weights[weight++] = new(index, checked(part.DataStart + tensor.Offset), tensor.Bytes);
                outputOffset = Aligned(checked(outputOffset + tensor.Bytes), first.Alignment);
            }
            next += length;
        }
        long outputBytes = checked(prefix.Length + outputOffset);
        if (outputBytes > MaxFileBytes) throw new InvalidDataException("The assembled model would exceed 1 TiB.");
        return new(prefix, weights, first.Alignment, outputBytes);
    }

    private static void ReadRange(Stream input, long position, Span<byte> remaining, CancellationToken token)
    {
        input.Position = position;
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(remaining.Length, 65536);
            input.ReadExactly(remaining[..size]);
            remaining = remaining[size..];
        }
    }
}
