using System.Buffers.Binary;

namespace Hermes.Images;

internal static class StaticImage
{
    // A decoder may expose only the first frame of an animated container. Check actual chunk
    // boundaries so arbitrary compressed pixel bytes cannot look like an animation marker.
    internal static void CheckChunks(ReadOnlySpan<byte> data, bool webp, CancellationToken token)
    {
        if (webp)
        {
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if (length < 4 || length > data.Length - 8) throw Invalid();
            data = data.Slice(12, (int)length - 4);
        }
        else data = data[8..];

        int header = webp ? 8 : 12;
        while (data.Length >= header)
        {
            token.ThrowIfCancellationRequested();
            uint size = webp ? BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) : BinaryPrimitives.ReadUInt32BigEndian(data);
            if (size > data.Length - header) throw Invalid();
            var kind = webp ? data[..4] : data.Slice(4, 4);
            if (webp)
            {
                if (kind.SequenceEqual("ANIM"u8) || kind.SequenceEqual("ANMF"u8) ||
                    kind.SequenceEqual("VP8X"u8) && (size != 10 || (data[8] & 2) != 0)) throw Invalid();
                size += size & 1;
                if (size > data.Length - header) throw Invalid();
            }
            else
            {
                if (kind.SequenceEqual("acTL"u8) || kind.SequenceEqual("fcTL"u8) || kind.SequenceEqual("fdAT"u8)) throw Invalid();
                if (kind.SequenceEqual("IEND"u8) && size == 0) return;
            }
            data = data[(header + (int)size)..];
        }
        if (!webp || !data.IsEmpty) throw Invalid();

        static InvalidDataException Invalid() => new("Choose a complete, non-animated image.");
    }
}
