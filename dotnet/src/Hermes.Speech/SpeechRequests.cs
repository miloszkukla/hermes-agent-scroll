using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Hermes.Speech;

internal static class SpeechRequests
{
    internal static HttpRequestMessage Transcribe(SpeechOptions options, string? key, byte[] bytes, AudioContainer audio)
    {
        string route = options.Provider switch
        {
            SpeechProvider.ElevenLabs => "speech-to-text",
            SpeechProvider.XAI => "stt",
            _ => "audio/transcriptions"
        };
        var request = Request(options, key, route);
        var form = new MultipartFormDataContent();
        request.Content = form;
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(audio.MediaType);
        // Upload a neutral name even when a caller supplied an absolute path.
        form.Add(file, "file", "voice" + audio.Extension);
        void Add(string name, string value) => form.Add(new StringContent(value), name);
        Add(options.Provider == SpeechProvider.ElevenLabs ? "model_id" : "model", options.Model.Trim());
        if (options.Provider == SpeechProvider.OpenAI)
        {
            Add("response_format", "json");
            if (!string.IsNullOrWhiteSpace(options.Prompt)) Add("prompt", options.Prompt.Trim());
        }
        foreach (var language in options.Languages)
        {
            Add(options.Provider == SpeechProvider.ElevenLabs ? "language_code" :
                options.LanguageList ? "languages[]" : "language", language);
            if (options.Provider == SpeechProvider.XAI) Add("format", "true");
        }
        return request;
    }

    internal static HttpRequestMessage Synthesize(SpeechOptions options, string? key, string text, string format, string id)
    {
        string route;
        Dictionary<string, object> fields;
        string voice = options.SelectedVoice;
        switch (options.Provider)
        {
            case SpeechProvider.ElevenLabs:
                var output = format == "opus" ? "opus_48000_64" : "mp3_44100_128";
                route = $"text-to-speech/{Uri.EscapeDataString(voice)}?output_format={output}";
                fields = new() { ["text"] = text, ["model_id"] = options.Model.Trim() };
                break;
            case SpeechProvider.XAI:
                route = "tts";
                fields = new()
                {
                    ["text"] = text, ["voice_id"] = voice, ["language"] = options.Languages.FirstOrDefault() ?? "en"
                };
                if (format == "wav") fields["output_format"] = new { codec = "wav", sample_rate = 24000 };
                break;
            default:
                route = "audio/speech";
                fields = new()
                {
                    ["model"] = options.Model.Trim(), ["voice"] = voice, ["input"] = text, ["response_format"] = format
                };
                if (!string.IsNullOrWhiteSpace(options.Instructions)) fields["instructions"] = options.Instructions.Trim();
                break;
        }
        if (options.Speed != 1) fields["speed"] = options.Speed;
        var request = Request(options, key, route);
        if (options.Provider == SpeechProvider.OpenAI) request.Headers.Add("x-idempotency-key", id);
        request.Content = JsonContent.Create(fields);
        return request;
    }

    private static HttpRequestMessage Request(SpeechOptions options, string? key, string route)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{options.BaseUrl.TrimEnd('/')}/{route}");
        if (key != null)
        {
            if (options.Provider == SpeechProvider.ElevenLabs)
                request.Headers.Add("xi-api-key", key);
            else
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        return request;
    }
}
