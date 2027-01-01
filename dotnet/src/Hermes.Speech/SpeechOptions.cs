using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Hermes.Speech;

public enum SpeechProvider { OpenAI, ElevenLabs, XAI }

/// <summary>One explicit API root and credential name per direction. No credential value is stored.</summary>
public sealed record SpeechOptions(
    string BaseUrl,
    string Model,
    string? KeyVariable = null,
    SpeechProvider Provider = SpeechProvider.OpenAI,
    string? Voice = null,
    string? Language = null,
    double Speed = 1,
    string Format = "mp3",
    string? Prompt = null,
    string? Instructions = null,
    int TimeoutSeconds = 60)
{
    internal string Codec => Format?.Trim().ToLowerInvariant() switch
    {
        "ogg" => "opus",
        { } format => format,
        _ => ""
    };

    [JsonIgnore]
    public string FileExtension => Codec switch
    {
        "opus" => ".ogg",
        "mp3" or "wav" or "flac" or "aac" => "." + Codec,
        _ => throw new ArgumentException("Choose a supported speech output format.")
    };

    [JsonIgnore]
    public int MaxTextLength => Provider switch
    {
        SpeechProvider.XAI => 15000,
        SpeechProvider.ElevenLabs => Model switch
        {
            "eleven_v3" or "eleven_ttv_v3" => 5000,
            "eleven_flash_v2" => 30000,
            "eleven_flash_v2_5" => 40000,
            _ => 10000
        },
        _ => 4096
    };

    internal bool LanguageList => Provider == SpeechProvider.OpenAI && Model is "gpt-transcribe" or "gpt-live-transcribe";

    internal string[] Languages => string.IsNullOrWhiteSpace(Language) || Language.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
        ? [] : Language.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    internal string SelectedVoice
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Voice)) return Voice.Trim();
            if (Provider == SpeechProvider.XAI) return "eve";
            return new Uri(BaseUrl).Host == "api.openai.com" &&
                Model.StartsWith("gpt-", StringComparison.Ordinal) && Model.Contains("-tts", StringComparison.Ordinal)
                ? "marin" : "alloy";
        }
    }

    /// <summary>Checks local settings only. Credentials are resolved when the user requests speech.</summary>
    public void Validate(bool synthesis)
    {
        if (!Enum.IsDefined(Provider)) throw new ArgumentException("Choose a supported speech provider.");
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) || BaseUrl.Length > 2048 ||
            BaseUrl.Any(char.IsWhiteSpace) || BaseUrl.Contains('\\') ||
            !(url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new ArgumentException("Use an HTTPS speech API root or loopback HTTP address without embedded credentials or query parameters.");
        if (!string.IsNullOrEmpty(KeyVariable) && !Regex.IsMatch(KeyVariable, @"\A[A-Za-z_][A-Za-z0-9_]{0,255}\z"))
            throw new ArgumentException("Use an environment variable name for the speech key.");
        if (TimeoutSeconds is < 1 or > 600)
            throw new ArgumentException("Use a speech timeout of 1–600 seconds.");
        if (Model == null || (!(synthesis && Provider == SpeechProvider.XAI) && string.IsNullOrWhiteSpace(Model)) ||
            Model.Length > 256 || Model.Any(char.IsControl))
            throw new ArgumentException("Choose a valid speech model.");
        if (Language?.Length > 256 || Language?.Any(char.IsControl) == true ||
            Languages.Length > (LanguageList && !synthesis ? 16 : 1) ||
            Languages.Any(code => !Regex.IsMatch(code, @"\A[A-Za-z]{2,8}(?:-[A-Za-z0-9]{1,8})*\z")))
            throw new ArgumentException("Use a language code such as en or pl-PL.");
        if (Prompt?.Length > 4096 || Instructions?.Length > 4096 || Prompt?.Contains('\0') == true || Instructions?.Contains('\0') == true)
            throw new ArgumentException("Speech hints and instructions must be at most 4,096 characters.");
        if (!double.IsFinite(Speed) || Speed is < 0.25 or > 4)
            throw new ArgumentException("Choose a speech speed between 0.25 and 4.");

        if (!synthesis)
        {
            if (Provider != SpeechProvider.OpenAI && !string.IsNullOrWhiteSpace(Prompt))
                throw new ArgumentException("Only OpenAI-compatible transcription accepts a vocabulary prompt.");
            return;
        }
        if (Voice?.Length > 256 || Voice?.Any(char.IsControl) == true)
            throw new ArgumentException("Invalid speech voice.");
        if (Provider == SpeechProvider.ElevenLabs &&
            (string.IsNullOrWhiteSpace(Voice) || !Regex.IsMatch(Voice, @"\A[A-Za-z0-9_-]+\z")))
            throw new ArgumentException("Provide an ElevenLabs voice ID.");
        if (Provider != SpeechProvider.OpenAI && !string.IsNullOrWhiteSpace(Instructions))
            throw new ArgumentException("Only OpenAI-compatible speech accepts instructions.");
        if (Provider == SpeechProvider.XAI && Speed is < 0.7 or > 1.5 ||
            Provider == SpeechProvider.ElevenLabs && Speed != 1)
            throw new ArgumentException("Use a speed of 0.25–4 for OpenAI, 0.7–1.5 for xAI or 1 for ElevenLabs.");
        bool supported = Provider switch
        {
            SpeechProvider.ElevenLabs => Codec is "mp3" or "opus",
            SpeechProvider.XAI => Codec is "mp3" or "wav",
            _ => Codec is "mp3" or "wav" or "opus" or "flac" or "aac"
        };
        if (!supported) throw new ArgumentException("Choose an output format supported by the speech provider.");
    }

    public override string ToString() => $"{Provider} speech";
}

public sealed record SpeechAudio(byte[] Data, string MediaType, string Extension);
public sealed record SpeechTranscript(string Text, string? Language = null, double? LanguageProbability = null)
{
    public override string ToString() => "Speech transcript";
}
