namespace Hermes.Speech;

/// <summary>Inspect the container before upload or export. No codecs, local processes or playback devices are opened.</summary>
internal readonly record struct AudioContainer(string Extension, string MediaType)
{
    internal static IReadOnlyList<string> Supported { get; } = Array.AsReadOnly(new[]
    {
        ".mp3", ".mp4", ".mpeg", ".mpga", ".m4a", ".wav", ".webm", ".ogg", ".oga", ".opus", ".aac", ".flac", ".caf"
    });

    internal static string InputExtension(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (!Supported.Contains(extension))
            throw new ArgumentException("Choose a supported voice note, such as MP3, WAV, M4A, Ogg or WebM.");
        return extension;
    }

    internal static AudioContainer ForUpload(string extension, ReadOnlySpan<byte> data)
    {
        var actual = Detect(data);
        bool matches = actual.Extension switch
        {
            ".mp3" => extension is ".mp3" or ".mpeg" or ".mpga",
            ".m4a" or ".mp4" => extension is ".m4a" or ".mp4",
            ".ogg" => extension is ".ogg" or ".oga" or ".opus",
            _ => extension == actual.Extension
        };
        if (!matches)
            throw new InvalidDataException("The voice note contents do not match its file extension.");
        return actual;
    }

    internal static SpeechAudio ForExport(byte[] data)
    {
        var container = Detect(data);
        if (container.Extension is not (".mp3" or ".ogg" or ".wav" or ".flac" or ".aac"))
            throw new InvalidDataException("The speech provider returned an unsupported audio container.");
        return new SpeechAudio(data, container.MediaType, container.Extension);
    }

    private static AudioContainer Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            throw new InvalidDataException("The audio file is empty or truncated.");
        if (data[4..8].SequenceEqual("ftyp"u8))
            return data[8..12].SequenceEqual("M4A "u8) || data[8..12].SequenceEqual("M4B "u8)
                ? new(".m4a", "audio/mp4") : new(".mp4", "audio/mp4");
        if ((data.StartsWith("RIFF"u8) || data.StartsWith("RF64"u8)) && data[8..12].SequenceEqual("WAVE"u8))
            return new(".wav", "audio/wav");
        if (data.StartsWith("OggS"u8)) return new(".ogg", "audio/ogg");
        if (data.StartsWith("fLaC"u8)) return new(".flac", "audio/flac");
        if (data.StartsWith("ID3"u8)) return new(".mp3", "audio/mpeg");
        if (data.StartsWith("caff"u8)) return new(".caf", "audio/x-caf");
        if (data.StartsWith((ReadOnlySpan<byte>)[0x1a, 0x45, 0xdf, 0xa3])) return new(".webm", "audio/webm");
        if (data[0] == 0xff && (data[1] & 0xe0) == 0xe0)
            return (data[1] & 0xf6) == 0xf0 ? new(".aac", "audio/aac") : new(".mp3", "audio/mpeg");
        throw new InvalidDataException("Unrecognized audio container.");
    }
}
