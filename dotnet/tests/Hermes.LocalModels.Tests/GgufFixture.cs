using System.Text;

namespace Hermes.LocalModels.Tests;

/// <summary>Small, entirely synthetic GGUF envelopes for reader and host tests.</summary>
public static class GgufFixture
{
    public static byte[] Model(string architecture = "llama", string name = "Fixture", int contextLength = 4096,
        int blockCount = 4, int embeddingLength = 512, int headCount = 8, int kvHeadCount = 2) =>
        Build([
            ("general.architecture", architecture), ("general.name", name),
            ($"{architecture}.context_length", contextLength), ($"{architecture}.block_count", blockCount),
            ($"{architecture}.embedding_length", embeddingLength), ($"{architecture}.attention.head_count", headCount),
            ($"{architecture}.attention.head_count_kv", kvHeadCount)
        ]);

    internal sealed record Tensor(string Name, uint Type, ulong[] Dimensions, ulong Offset = 0);
    internal sealed record Custom(uint Type, Action<BinaryWriter> Write);

    private static (string Key, object Value)[] SplitMetadata =>
    [
        ("general.architecture", "llama"), ("general.name", "Synthetic split"),
        ("llama.context_length", 4096), ("llama.block_count", 4), ("llama.embedding_length", 512),
        ("llama.attention.head_count", 8), ("llama.attention.head_count_kv", 2)
    ];

    /// <summary>Two synthetic weight shards with an optional extra metadata-only part at the front.</summary>
    public static byte[][] Split(bool metadataOnlyFirst = false)
    {
        ushort count = metadataOnlyFirst ? (ushort)3 : (ushort)2;
        var result = new byte[count][];
        for (ushort part = 0; part < count; part++)
        {
            int tensor = part - (metadataOnlyFirst ? 1 : 0);
            (string, object)[] metadata = part == 0 ? SplitMetadata : [];
            result[part] = Build([..metadata, ("split.no", part), ("split.tensors.count", 2), ("split.count", count)],
                tensor < 0 ? [] : [new(tensor == 0 ? "token_embd.weight" : "output.weight", 0, [16])],
                dataBytes: tensor < 0 ? 0 : 64);
            if (tensor >= 0) result[part].AsSpan(^64).Fill((byte)(tensor + 1));
        }
        return result;
    }

    public static byte[] Combined()
    {
        byte[] result = Build(SplitMetadata, [new("token_embd.weight", 0, [16]), new("output.weight", 0, [16], 64)],
            dataBytes: 128);
        result.AsSpan(^128..^64).Fill(1);
        result.AsSpan(^64).Fill(2);
        return result;
    }

    internal static byte[] Build((string Key, object Value)[] metadata, Tensor[]? tensors = null,
        int version = 3, int alignment = 32, int dataBytes = 64)
    {
        tensors ??= [new("token_embd.weight", 0, [16])];
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write("GGUF"u8);
        writer.Write(version);
        writer.Write((ulong)tensors.Length);
        writer.Write((ulong)metadata.Length);
        foreach (var (key, value) in metadata)
        {
            Text(writer, key);
            writer.Write(TypeOf(value));
            Value(writer, value);
        }
        foreach (var tensor in tensors)
        {
            Text(writer, tensor.Name);
            writer.Write((uint)tensor.Dimensions.Length);
            foreach (ulong dimension in tensor.Dimensions) writer.Write(dimension);
            writer.Write(tensor.Type);
            writer.Write(tensor.Offset);
        }
        while (buffer.Position % alignment != 0) writer.Write((byte)0);
        writer.Write(new byte[dataBytes]);
        return buffer.ToArray();
    }

    private static void Text(BinaryWriter writer, string value)
    {
        writer.Write((ulong)Encoding.UTF8.GetByteCount(value));
        writer.Write(Encoding.UTF8.GetBytes(value));
    }

    private static uint TypeOf(object value) => value switch
    {
        byte => 0, sbyte => 1, ushort => 2, short => 3, uint => 4, int => 5, float => 6, bool => 7, string => 8,
        Array => 9, ulong => 10, long => 11, double => 12, Custom field => field.Type,
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static void Value(BinaryWriter writer, object value)
    {
        switch (value)
        {
            case byte n: writer.Write(n); break;
            case sbyte n: writer.Write(n); break;
            case ushort n: writer.Write(n); break;
            case short n: writer.Write(n); break;
            case uint n: writer.Write(n); break;
            case int n: writer.Write(n); break;
            case float n: writer.Write(n); break;
            case bool n: writer.Write(n); break;
            case ulong n: writer.Write(n); break;
            case long n: writer.Write(n); break;
            case double n: writer.Write(n); break;
            case string text: Text(writer, text); break;
            case Custom other: other.Write(writer); break;
            case Array array:
                writer.Write(TypeOf(array.GetValue(0)!));
                writer.Write((ulong)array.Length);
                foreach (var item in array) Value(writer, item);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(value));
        }
    }
}
