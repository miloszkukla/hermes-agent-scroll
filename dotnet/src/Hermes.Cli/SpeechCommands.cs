using System.Globalization;
using System.Text;
using Hermes.Speech;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private SpeechOptions SpeechRoute(bool synthesis, string? destination)
    {
        var saved = synthesis ? _host.Settings.Speech : _host.Settings.Transcription;
        var provider = _args.Get("provider") is not { } name ? saved?.Provider ?? SpeechProvider.OpenAI :
            Canonical(name) switch
            {
                "openai" or "custom" or "openaicompatible" => SpeechProvider.OpenAI,
                "elevenlabs" => SpeechProvider.ElevenLabs,
                "xai" => SpeechProvider.XAI,
                _ => throw new ArgumentException("Choose openai, elevenlabs or xai for speech.")
            };
        if (saved != null && provider != saved.Provider && !_args.Has("base-url"))
            throw new ArgumentException("Supply --base-url when selecting another speech provider.");
        string url = _args.Get("base-url") ?? saved?.BaseUrl ??
            throw new ArgumentException("Configure the speech route in Settings or supply --base-url and --model.");
        bool sameRoute = saved != null && provider == saved.Provider && saved.BaseUrl.TrimEnd('/') == url.TrimEnd('/');
        var route = sameRoute ? saved! : new SpeechOptions(url, "", Provider: provider);
        string extension = Path.GetExtension(destination ?? "").ToLowerInvariant();
        string format = _args.Get("audio-format") ?? extension switch
        {
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".opus" or ".aac" => extension[1..],
            _ => route.Format
        };
        double speed = route.Speed;
        if (_args.Get("speed") is { } raw && !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out speed))
            throw new ArgumentException("Supply --speed as a number.");
        var options = route with
        {
            Model = _args.Get("model") ?? route.Model,
            KeyVariable = _args.Get("key-variable") ?? route.KeyVariable,
            Voice = _args.Get("voice") ?? route.Voice,
            Language = _args.Get("language") ?? route.Language,
            Speed = speed,
            Format = format,
            Prompt = _args.Get("prompt") ?? route.Prompt,
            Instructions = _args.Get("instructions") ?? route.Instructions
        };
        options.Validate(synthesis);
        return options;
    }

    private async Task<int> SpeechAsync(bool synthesis, CancellationToken token)
    {
        string? destination = _args.Get("output");
        if (synthesis && (string.IsNullOrWhiteSpace(destination) || destination == "-"))
            throw new ArgumentException("Supply --output FILE to save the generated audio.");
        if (!synthesis && destination == "-")
            destination = null;
        if (_args.StreamJson)
            throw new ArgumentException("Speech file commands support --json or plain output.");
        if (!synthesis && (_args.Has("speed") || _args.Has("audio-format") || _args.Has("voice") || _args.Has("instructions")))
            throw new ArgumentException("Use --prompt and --language for transcription hints.");
        if (synthesis && _args.Has("prompt"))
            throw new ArgumentException("Use --instructions for speech directions.");
        var options = SpeechRoute(synthesis, destination);
        if (synthesis && Path.GetExtension(destination) == "")
            destination += options.FileExtension;

        string? source = _args.Get("input") ?? _args.Get("query-file");
        if (source != null && (_args.At(1) != null || _args.Has("query")) ||
            _args.Has("input") && _args.Has("query-file") || _args.Has("query") && _args.At(1) != null)
            throw new ArgumentException("Supply one input file or one text argument.");
        if (!synthesis)
        {
            source ??= _args.Require(1, "Supply the audio file to transcribe.");
            if (_args.At(2) != null || source == "-")
                throw new ArgumentException("Supply one named audio file.");
        }
        if (destination != null)
        {
            destination = Path.GetFullPath(destination);
            if (!Directory.Exists(Path.GetDirectoryName(destination)) || Directory.Exists(destination))
                throw new ArgumentException("Choose a file in an existing output directory.");
            if (source is not (null or "-") && SamePath(destination, source))
                throw new ArgumentException("Use a different output file to preserve the input.");
        }
        bool replace = destination != null && File.Exists(destination);
        if (replace && !await ConfirmAsync($"Replace {destination}?", token))
            return 1;

        using var speech = new SpeechClient();
        if (!synthesis)
        {
            await using var file = File.OpenRead(source!);
            var result = await speech.TranscribeDetailedAsync(options, Path.GetFileName(source!), file, token);
            if (destination == null)
                return Print(result, result.Text);
            await SavePrivateAsync(destination, Encoding.UTF8.GetBytes(result.Text), replace, token);
            return Print(new { path = destination, result.Language, result.LanguageProbability }, destination);
        }

        string text = source != null ? await ReadTextAsync(source, token) :
            _args.Get("query") ?? (_args.At(1) == null && !terminal ? await input.ReadToEndAsync(token) : _args.Join(1));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var audio = await speech.SynthesizeAsync(options, text, token);
        string actual = Path.GetExtension(destination!).Equals(audio.Extension, StringComparison.OrdinalIgnoreCase)
            ? destination! : Path.ChangeExtension(destination!, audio.Extension);
        if (source is not (null or "-") && SamePath(actual, source))
            throw new IOException("Returned audio format conflicts with the source file.");
        // A provider can fall back to another container. An overwrite decision only covers the original path.
        await SavePrivateAsync(actual, audio.Data, replace && SamePath(actual, destination!), token);
        return Print(new { path = actual, audio.MediaType, bytes = audio.Data.Length }, actual);
    }

    private static bool SamePath(string first, string second) =>
        Path.GetFullPath(first).Equals(Path.GetFullPath(second),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static async Task SavePrivateAsync(string path, byte[] bytes, bool replace, CancellationToken token)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                await stream.WriteAsync(bytes, token);
                await stream.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, replace);
        }
        finally { File.Delete(temp); }
    }
}
