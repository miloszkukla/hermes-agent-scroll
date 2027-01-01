using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NLayer;

namespace Hermes.Audio;

/// <summary>16-bit little-endian preview audio. Keep playback decoding bounded even for small compressed files.</summary>
internal readonly record struct VoicePcm(int Rate, int Channels, ReadOnlyMemory<byte> Data)
{
    internal const int RecordingRate = 16000;
    private const int PreviewLimit = 64 * 1024 * 1024;
    internal int BytesPerSecond => Rate * Channels * 2;

    internal static byte[] Wav(ReadOnlySpan<byte> samples)
    {
        if (samples.Length == 0 || samples.Length % 2 != 0) throw new InvalidDataException("No microphone samples were received.");
        var file = new byte[checked(44 + samples.Length)];
        var header = file.AsSpan(0, 44);
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], samples.Length + 36);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], RecordingRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], RecordingRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], samples.Length);
        samples.CopyTo(file.AsSpan(44));
        return file;
    }

    internal static VoicePcm Decode(byte[] file, string extension, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Length is 0 or > 16 * 1024 * 1024) throw new InvalidDataException("Invalid audio length.");
        return extension switch
        {
            ".wav" => ReadWav(file),
            ".mp3" => ReadMp3(file, token),
            _ => throw new InvalidDataException("Playback supports MP3 and 16-bit PCM WAV. Save other formats for an external player.")
        };
    }

    private static VoicePcm ReadWav(byte[] file)
    {
        static InvalidDataException Unsupported() => new("Use a complete 16-bit PCM WAV for playback.");
        ReadOnlySpan<byte> bytes = file;
        if (bytes.Length < 44 || !bytes.StartsWith("RIFF"u8) || !bytes[8..].StartsWith("WAVE"u8))
            throw Unsupported();
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        if (length != bytes.Length - 8 && length != uint.MaxValue) throw Unsupported();
        int channels = 0, rate = 0;
        for (int position = 12; position <= bytes.Length - 8;)
        {
            var id = bytes.Slice(position, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(position + 4)..]);
            position += 8;
            if (size == uint.MaxValue && id.SequenceEqual("data"u8)) size = (uint)(bytes.Length - position);
            if (size > bytes.Length - position) throw Unsupported();
            var chunk = bytes.Slice(position, (int)size);
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || channels != 0 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk) != 1 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) != 16) throw Unsupported();
                channels = BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
                if (channels is not (1 or 2) || rate is < 8000 or > 96000 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk[12..]) != channels * 2 ||
                    BinaryPrimitives.ReadInt32LittleEndian(chunk[8..]) != rate * channels * 2) throw Unsupported();
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (channels == 0 || size == 0 || size % (channels * 2) != 0) throw Unsupported();
                return new(rate, channels, file.AsMemory(position, (int)size));
            }
            position += (int)size + (int)(size % 2);
        }
        throw Unsupported();
    }

    private static VoicePcm ReadMp3(byte[] file, CancellationToken token)
    {
        try
        {
            using var input = new MemoryStream(file, false);
            using var decoder = new MpegFile(input);
            if (decoder.Channels is not (1 or 2) || decoder.SampleRate is < 8000 or > 96000)
                throw new InvalidDataException("Unsupported MP3 sample format.");
            var buffer = new float[8192];
            var samples = new short[buffer.Length];
            using var decoded = new MemoryStream();
            int read;
            while ((read = decoder.ReadSamples(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if (decoded.Length + 2 * read > PreviewLimit)
                    throw new InvalidDataException("This response is too long to preview. Save the audio to a file.");
                for (int i = 0; i < read; i++)
                    samples[i] = (short)(Math.Clamp(buffer[i], -1f, 1f) * short.MaxValue);
                decoded.Write(MemoryMarshal.AsBytes(samples.AsSpan(0, read)));
            }
            if (decoded.Length == 0 || decoded.Length % (2 * decoder.Channels) != 0)
                throw new InvalidDataException("No complete MP3 frames were received.");
            return new(decoder.SampleRate, decoder.Channels, decoded.GetBuffer().AsMemory(0, (int)decoded.Length));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or InvalidDataException))
        {
            throw new InvalidDataException("The response could not be decoded as MP3.");
        }
    }
}
