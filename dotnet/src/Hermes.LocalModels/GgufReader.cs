using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.LocalModels;

/// <summary>Reads a single little-endian GGUF v2/v3 without opening paths or reading tensor data.</summary>
public static partial class GgufReader
{
    public const int MaxHeaderBytes = 64 * 1024 * 1024;
    public const long MaxFileBytes = 1L << 40;
    internal const int MaxTensors = 131072;
    internal const int MaxAlignment = 4096;
    private const int MaxBlocks = 8192;
    private const int MaxCacheSlots = 65536;
    private const int MaxDimension = 1 << 20;
    private const int MaxHeads = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [GeneratedRegex(@"-[0-9]+-of-[0-9]+\.gguf\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SplitName();

    [GeneratedRegex(@"(?:^|[-_.])mmproj(?:[-_.]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ProjectorName();

    private static bool MtpName(string leaf) =>
        leaf.Length > 3 && leaf.StartsWith("mtp", StringComparison.OrdinalIgnoreCase) && leaf[3] is '-' or '_' or '.';

    internal static bool IsCompanionName(string leaf) => ProjectorName().IsMatch(leaf) || MtpName(leaf);

    /// <summary>
    /// Read from offset zero. The stream must report the complete file length even when its readable view
    /// is limited to the header. The caller retains ownership and the original position is restored.
    /// </summary>
    public static GgufHeader Read(Stream stream, string fileName, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        token.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("Choose a readable, seekable GGUF stream.", nameof(stream));
        if (fileName.Length > 32768) throw new InvalidDataException("The GGUF path is too long.");
        string leaf = fileName[(Math.Max(fileName.LastIndexOf('/'), fileName.LastIndexOf('\\')) + 1)..];
        if (leaf.Length is <= 5 or > 1024 || !leaf.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || leaf.Any(char.IsControl))
            throw new InvalidDataException("Choose a .gguf file.");
        if (SplitName().IsMatch(leaf)) throw SplitFile();
        long length = stream.Length;
        if (length is < 24 or > MaxFileBytes)
            throw new InvalidDataException("The GGUF file is too short or exceeds 1 TiB.");
        long start = stream.Position;
        try
        {
            stream.Position = 0;
            return new Parser(stream, length, token).Read(leaf);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("The GGUF header is truncated.", ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("A GGUF size or dimension exceeds the supported range.", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("The GGUF header contains invalid UTF-8.", ex);
        }
        finally { stream.Position = start; }
    }

    private static InvalidDataException SplitFile() =>
        new("A split GGUF part cannot be used directly. Merge the full set first or choose a single-file model.");

    private sealed partial class Parser(Stream stream, long length, CancellationToken token, int headerLimit = MaxHeaderBytes)
    {
        private readonly byte[] _scratch = new byte[16384];
        private readonly long _limit = Math.Min(headerLimit, length);
        private int _position;
        private int _elementsLeft = 4 * 1024 * 1024;
        private int _shapeElementsLeft = 65536;
        private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int[]> _arrays = new(StringComparer.Ordinal);
        private string _architecture = "";
        private string? _name;
        private string _type = "model";
        private bool _adapter;
        private int? _tokenCount;

        public GgufHeader Read(string leaf)
        {
            if (!Take(4).SequenceEqual("GGUF"u8)) throw new InvalidDataException("Missing GGUF signature.");
            uint version = U32();
            if (version is not (2 or 3)) throw new InvalidDataException("Expected a little-endian GGUF v2 or v3 file.");
            int tensors = Count(MaxTensors), fields = Count(16384);
            if (tensors == 0 || fields == 0) throw new InvalidDataException("The GGUF file lacks metadata or weights.");
            // Every nonempty name, length field and type tag must fit before any declared count drives a loop.
            Require(33L * tensors + 14L * fields);

            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < fields; i++)
            {
                string key = Identifier(256);
                if (!keys.Add(key)) throw new InvalidDataException("A GGUF metadata key is duplicated.");
                if (key.StartsWith("split.", StringComparison.OrdinalIgnoreCase)) throw SplitFile();
                Field(key, U32());
            }
            if (_architecture.Length == 0) throw new InvalidDataException("Missing GGUF architecture.");
            var layout = ReadTensors(tensors);
            token.ThrowIfCancellationRequested();
            return Describe(leaf, (int)version, length, tensors, layout);
        }

        private void Require(long size)
        {
            if (size < 0 || size > _limit - _position)
                throw new InvalidDataException("The GGUF header is truncated or exceeds 64 MiB.");
        }

        private ReadOnlySpan<byte> Take(int size)
        {
            token.ThrowIfCancellationRequested();
            Require(size);
            stream.ReadExactly(_scratch, 0, size);
            _position += size;
            return _scratch.AsSpan(0, size);
        }

        private uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        private ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        private int Count(int max)
        {
            ulong count = U64();
            if (count > (ulong)max) throw new InvalidDataException("A GGUF count or length exceeds its limit.");
            return (int)count;
        }

        private string Identifier(int max)
        {
            string value = Utf8.GetString(Take(Count(max)));
            if (value.Length == 0 || value.Any(c => c is < '!' or > '~'))
                throw new InvalidDataException("Invalid GGUF key or tensor name.");
            return value;
        }

        private int Integer(uint type)
        {
            int value = type switch
            {
                0 => Take(1)[0], 1 => (sbyte)Take(1)[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(Take(2)),
                3 => BinaryPrimitives.ReadInt16LittleEndian(Take(2)),
                4 or 5 => checked((int)U32()), 10 or 11 => checked((int)U64()),
                _ => throw new InvalidDataException("Expected a GGUF integer.")
            };
            if (value < 0) throw new InvalidDataException("Expected a nonnegative GGUF integer.");
            return value;
        }

        private static int Width(uint type) => type switch
        {
            0 or 1 or 7 => 1,
            2 or 3 => 2,
            4 or 5 or 6 => 4,
            10 or 11 or 12 => 8,
            _ => throw new InvalidDataException("Unsupported GGUF metadata type.")
        };

        private (uint Element, int Count) ArrayHeader()
        {
            uint element = U32();
            int count = Count(Math.Min(2 * 1024 * 1024, _elementsLeft));
            _elementsLeft -= count;
            int width = element switch { 8 => 8, 9 => 12, _ => Width(element) };
            Require((long)count * width);
            return (element, count);
        }

        private void Field(string key, uint type)
        {
            if (key is "general.architecture" or "general.name" or "general.type")
            {
                if (type != 8) throw new InvalidDataException("Expected a GGUF text field.");
                if (key == "general.name")
                {
                    _name = Utf8.GetString(Take(Count(1024)));
                    if (_name.Any(c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
                        throw new InvalidDataException("Invalid GGUF model name.");
                    _name = _name.Trim();
                    if (_name.Length == 0) _name = null;
                }
                else if (key == "general.type") _type = Identifier(64);
                else
                {
                    _architecture = Identifier(64);
                    if (_architecture.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                        throw new InvalidDataException("Invalid GGUF architecture.");
                }
                return;
            }

            if (key == "tokenizer.ggml.tokens")
            {
                if (type != 9) throw new InvalidDataException("Expected a GGUF token list.");
                var (element, count) = ArrayHeader();
                if (element != 8 || count == 0) throw new InvalidDataException("Invalid GGUF token list.");
                _tokenCount = count;
                for (int i = 0; i < count; i++) SkipString();
                return;
            }
            if (key.StartsWith("adapter.", StringComparison.Ordinal)) _adapter = true;
            // Architecture fields can precede general.architecture. Keep only the bounded numeric fields we use.
            string suffix = key[(key.IndexOf('.') + 1)..];
            bool vector = suffix is "attention.head_count" or "attention.head_count_kv" or "attention.sliding_window_pattern";
            if (vector && type == 9)
            {
                var (element, count) = ArrayHeader();
                if (count == 0 || count > MaxBlocks || count > _shapeElementsLeft)
                    throw new InvalidDataException("Invalid GGUF per-layer array size.");
                _shapeElementsLeft -= count;
                int[] values = new int[count];
                for (int i = 0; i < count; i++)
                {
                    if (element == 7 && suffix == "attention.sliding_window_pattern")
                    {
                        values[i] = Take(1)[0];
                        if (values[i] > 1) throw new InvalidDataException("Invalid GGUF boolean.");
                    }
                    else values[i] = Integer(element);
                }
                _arrays.Add(key, values);
            }
            else if (vector || key is "general.alignment" or "general.file_type" or "clip.vision.projection_dim" or "clip.audio.projection_dim" ||
                suffix is "block_count" or "context_length" or "embedding_length" or "vocab_size" or "full_attention_interval"
                    or "attention.key_length" or "attention.value_length" or "attention.sliding_window"
                    or "attention.key_length_swa" or "attention.value_length_swa" or "ssm.inner_size" or "ssm.state_size"
                    or "ssm.conv_kernel" or "ssm.group_count" or "loop.start" or "loop.end" or "loop.count")
                _numbers.Add(key, Integer(type));
            else Skip(type, 1, 0);
        }

        private void Skip(uint type, int count, int depth)
        {
            if (type == 8)
            {
                for (int i = 0; i < count; i++) SkipString();
            }
            else if (type == 9)
            {
                if (depth >= 4) throw new InvalidDataException("GGUF arrays are nested too deeply.");
                for (int i = 0; i < count; i++)
                {
                    var (element, size) = ArrayHeader();
                    Skip(element, size, depth + 1);
                }
            }
            else
            {
                int left = checked(count * Width(type));
                while (left > 0)
                {
                    var chunk = Take(Math.Min(_scratch.Length, left));
                    if (type == 7 && chunk.ContainsAnyExcept((byte)0, (byte)1))
                        throw new InvalidDataException("Invalid GGUF boolean.");
                    left -= chunk.Length;
                }
            }
        }

        private void SkipString()
        {
            int length = Count(16 * 1024 * 1024);
            Require(length);
            if (length <= _scratch.Length) Utf8.GetCharCount(Take(length));
            else ValidateLargeString(length);
        }

        private void ValidateLargeString(int left)
        {
            var decoder = Utf8.GetDecoder();
            Span<char> buffer = stackalloc char[2049];
            while (left > 0)
            {
                int size = Math.Min(2048, left);
                left -= size;
                decoder.GetChars(Take(size), buffer, left == 0);
            }
        }
    }
}
