using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

/// <summary>Reads local loose objects and version 2 pack indexes. No alternates, remotes or replacement refs.</summary>
internal sealed class GitObjects(GitSource source)
{
    private const int ObjectLimit = 4 * 1024 * 1024;
    private const int NamesOffset = 8 + 256 * 4;
    private sealed record Pack(string Path, byte[] Index, int Count);
    private sealed record Value(string Kind, byte[] Payload);
    private List<Pack>? _packs;
    private int Width => source.HashBytes;

    internal byte[] Read(string id, string kind)
    {
        var item = Find(id, 0);
        Require(item.Kind == kind);
        return item.Payload;
    }

    private Value Find(string id, int depth)
    {
        source.Token.ThrowIfCancellationRequested();
        Require(depth <= 64 && id.Length == 2 * Width && id.All(char.IsAsciiHexDigitLower));
        var path = "objects/" + id[..2] + "/" + id[2..];
        var expected = Convert.FromHexString(id);
        var item = source.Exists(path) ? Loose(path) : Packed(expected, depth);
        Require(expected.AsSpan().SequenceEqual(source.Hash(item.Kind, item.Payload)));
        return item;
    }

    private Value Loose(string path)
    {
        using var file = new MemoryStream(source.Read(path, ObjectLimit + 65_536));
        using var z = new ZLibStream(file, CompressionMode.Decompress);
        Span<byte> header = stackalloc byte[64];
        var n = 0;
        while (ReadByte(z) is var b and not 0)
        {
            Require(n < header.Length);
            header[n++] = (byte)b;
        }
        var space = header[..n].IndexOf((byte)' ');
        Require(space > 0);
        var kind = Encoding.ASCII.GetString(header[..space]);
        Require(int.TryParse(header[(space + 1)..n], out var size));
        return new(kind, Inflate(z, size));
    }

    private byte[] Inflate(Stream z, int size)
    {
        Require(size is >= 0 and <= ObjectLimit);
        source.Charge(size);
        var data = new byte[size];
        z.ReadExactly(data);
        Require(z.ReadByte() == -1);
        return data;
    }

    private List<Pack> Indexes()
    {
        var result = new List<Pack>();
        if (!source.Exists("objects/pack"))
            return result;
        foreach (var name in source.Entries(source.Files, "objects/pack"))
        {
            if (!name.StartsWith("pack-", StringComparison.Ordinal) || !name.EndsWith(".idx", StringComparison.Ordinal))
                continue;
            Require(result.Count < 32 && name.Length == 9 + Width * 2 && name[5..^4].All(char.IsAsciiHexDigitLower));
            var index = source.Read("objects/pack/" + name, 32 * 1024 * 1024);
            source.VerifyChecksum(index);
            Require(Number(index, 0) == unchecked((int)0xff744f63) && Number(index, 4) == 2);
            var count = 0;
            for (var i = 8; i < NamesOffset; i += 4)
            {
                var next = Number(index, i);
                Require(next >= count);
                count = next;
            }
            var extra = index.Length - (NamesOffset + (long)count * (Width + 8) + Width * 2);
            Require(extra >= 0 && extra % 8 == 0 && extra <= count * 8L);
            Require(index.AsSpan(index.Length - Width * 2, Width).SequenceEqual(Convert.FromHexString(name[5..^4])));
            result.Add(new("objects/pack/" + name[..^4] + ".pack", index, count));
        }
        return result;
    }

    private Value Packed(byte[] id, int depth)
    {
        foreach (var pack in _packs ??= Indexes())
        {
            var low = 0;
            var high = pack.Count - 1;
            while (low <= high)
            {
                var mid = (low + high) / 2;
                var order = id.AsSpan().SequenceCompareTo(pack.Index.AsSpan(NamesOffset + mid * Width, Width));
                if (order < 0)
                    high = mid - 1;
                else if (order > 0)
                    low = mid + 1;
                else
                {
                    var table = NamesOffset + pack.Count * (Width + 4);
                    long offset = Number(pack.Index, table + mid * 4);
                    if (offset < 0)
                    {
                        var at = table + pack.Count * 4 + (offset & 0x7fff_ffffL) * 8;
                        Require(at <= pack.Index.Length - Width * 2 - 8);
                        offset = BinaryPrimitives.ReadInt64BigEndian(pack.Index.AsSpan((int)at));
                    }
                    return Unpack(pack, offset, depth);
                }
            }
        }
        throw new InvalidOperationException("A required local Git object is unavailable. External object stores are unsupported.");
    }

    private Value Unpack(Pack pack, long offset, int depth)
    {
        source.Token.ThrowIfCancellationRequested();
        Require(depth <= 64);
        int type;
        long distance = 0;
        string? reference = null;
        byte[] bytes;
        using (var file = source.Files.OpenGitFile(pack.Path, out var stamp))
        {
            Require(offset >= 12 && offset < file.Length - Width);
            Span<byte> header = stackalloc byte[12];
            file.ReadExactly(header);
            Require(header[..4].SequenceEqual("PACK"u8) && Number(header, 4) is 2 or 3 && Number(header, 8) == pack.Count);
            file.Position = file.Length - Width;
            var trailer = new byte[Width];
            file.ReadExactly(trailer);
            Require(trailer.AsSpan().SequenceEqual(pack.Index.AsSpan(pack.Index.Length - Width * 2, Width)));
            file.Position = offset;
            var b = ReadByte(file);
            type = (b >> 4) & 7;
            var length = b & 15;
            for (var shift = 4; (b & 128) != 0; shift += 7)
            {
                Require(shift < 24);
                b = ReadByte(file);
                length |= (b & 127) << shift;
            }
            if (type == 6)
            {
                distance = Distance(() => ReadByte(file));
                Require(distance > 0 && distance <= offset - 12);
            }
            else if (type == 7)
            {
                file.ReadExactly(trailer);
                reference = Convert.ToHexStringLower(trailer);
            }
            using var compressed = new PackSlice(file, source);
            using var z = new ZLibStream(compressed, CompressionMode.Decompress);
            bytes = Inflate(z, length);
            Require(FileAccessPolicy.Stamp(source.Files.Resolve(pack.Path)) == stamp);
        }
        if (type is 6 or 7)
        {
            var basis = reference == null ? Unpack(pack, offset - distance, depth + 1) : Find(reference, depth + 1);
            return new(basis.Kind, Apply(basis.Payload, bytes));
        }
        return new(type switch { 1 => "commit", 2 => "tree", 3 => "blob", _ => throw new InvalidDataException() }, bytes);
    }

    private byte[] Apply(byte[] basis, byte[] delta)
    {
        var i = 0;
        int Next() => i < delta.Length ? delta[i++] : throw new InvalidDataException();
        int Size()
        {
            var n = 0;
            for (var shift = 0; shift < 24; shift += 7)
            {
                var b = Next();
                n |= (b & 127) << shift;
                if ((b & 128) == 0)
                    return n;
            }
            throw new InvalidDataException();
        }
        Require(Size() == basis.Length);
        var size = Size();
        Require(size <= ObjectLimit);
        source.Charge(size);
        var output = new byte[size];
        var written = 0;
        while (i < delta.Length)
        {
            if ((i & 4095) == 0)
                source.Token.ThrowIfCancellationRequested();
            var op = Next();
            if ((op & 128) == 0)
            {
                Require(op > 0 && op <= delta.Length - i && op <= size - written);
                delta.AsSpan(i, op).CopyTo(output.AsSpan(written));
                written += op;
                i += op;
                continue;
            }
            var offset = 0;
            var length = 0;
            for (var bit = 0; bit < 4; ++bit)
                if ((op & (1 << bit)) != 0)
                    offset |= Next() << (8 * bit);
            for (var bit = 0; bit < 3; ++bit)
                if ((op & (16 << bit)) != 0)
                    length |= Next() << (8 * bit);
            if (length == 0)
                length = 65536;
            Require(offset >= 0 && offset <= basis.Length - length && length <= size - written);
            basis.AsSpan(offset, length).CopyTo(output.AsSpan(written));
            written += length;
        }
        Require(written == size);
        return output;
    }

    private static int ReadByte(Stream input) => input.ReadByte() is >= 0 and var b ? b : throw new InvalidDataException();

    // A corrupt compressed stream could otherwise consume the entire rest of a multi-gigabyte pack.
    private sealed class PackSlice(Stream file, GitSource source) : Stream
    {
        private int _left = ObjectLimit + 65_536;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            Require(_left > 0);
            var n = file.Read(buffer[..Math.Min(buffer.Length, _left)]);
            source.Charge(n);
            _left -= n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
