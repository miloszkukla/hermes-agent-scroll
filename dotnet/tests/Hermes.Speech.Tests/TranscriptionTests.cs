using System.Text.Json;
using static Hermes.Speech.Tests.SpeechFixture;

namespace Hermes.Speech.Tests;

public sealed class TranscriptionTests
{
    [Fact]
    public async Task OpenAiUploadsMultipartWithMinimalFilenameAndProperlyScopedCredential()
    {
        using var source = Clip();
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Root + "/audio/transcriptions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Key, request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("xi-api-key"));
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var file = Assert.Single(form, part => Name(part) == "file");
            Assert.Equal("voice.wav", file.Headers.ContentDisposition!.FileName!.Trim('"'));
            Assert.Equal("audio/wav", file.Headers.ContentType!.MediaType);
            Assert.Equal(source.ToArray(), await file.ReadAsByteArrayAsync(token));
            var fields = await FieldsAsync(form, token);
            Assert.Equal("whisper-1", fields["model"].Single());
            Assert.Equal("json", fields["response_format"].Single());
            Assert.Equal("pl-PL", fields["language"].Single());
            Assert.Equal("Hermes names", fields["prompt"].Single());
            Assert.DoesNotContain("private", await form.ReadAsStringAsync(token));
            return Text("""{"text":"  Cześć!  ","language":"pl","language_probability":0.97,"usage":{}}""");
        });

        var result = await client.TranscribeDetailedAsync(Stt with { BaseUrl = Root + "/", Language = "pl-PL", Prompt = "Hermes names" },
            "/private/family-names.WAV", source, Token);
        Assert.Equal(new SpeechTranscript("Cześć!", "pl", 0.97), result);
        Assert.True(source.CanRead);
        Assert.DoesNotContain(result.Text, result.ToString());
    }

    [Fact]
    public async Task GptTranscribeUsesRepeatedLanguageFields()
    {
        using var client = Client(async (request, token) =>
        {
            var fields = await FieldsAsync(Assert.IsType<MultipartFormDataContent>(request.Content), token);
            Assert.Equal(["pl", "en", "ja-JP"], fields["languages[]"]);
            Assert.False(fields.ContainsKey("language"));
            return Text(" typed plain text ", "text/plain");
        });
        using var audio = Clip();
        string result = await client.TranscribeAsync(Stt with { Model = "gpt-transcribe", Language = "pl, en,ja-JP" },
            "test.wav", audio, Token);
        Assert.Equal("typed plain text", result);
    }

    [Theory]
    [InlineData(SpeechProvider.XAI, "de")]
    [InlineData(SpeechProvider.XAI, null)]
    [InlineData(SpeechProvider.ElevenLabs, "de")]
    [InlineData(SpeechProvider.ElevenLabs, "auto")]
    public async Task ProviderSpecificFormsDoNotMixCredentialSchemes(SpeechProvider provider, string? language)
    {
        bool eleven = provider == SpeechProvider.ElevenLabs;
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(Root + (eleven ? "/speech-to-text" : "/stt"), request.RequestUri!.AbsoluteUri);
            Assert.Equal(!eleven, request.Headers.Authorization != null);
            Assert.Equal(eleven, request.Headers.Contains("xi-api-key"));
            if (eleven) Assert.Equal(Key, request.Headers.GetValues("xi-api-key").Single());
            var fields = await FieldsAsync(Assert.IsType<MultipartFormDataContent>(request.Content), token);
            Assert.Equal("selected-model", fields[eleven ? "model_id" : "model"].Single());
            Assert.Equal(language == "de", fields.ContainsKey(eleven ? "language_code" : "language"));
            Assert.Equal(!eleven && language == "de", fields.ContainsKey("format"));
            Assert.False(fields.ContainsKey("response_format"));
            return Text("""{"text":" Test ","language_code":"de","language_probability":3}""");
        });
        using var audio = Clip("OggS");
        var result = await client.TranscribeDetailedAsync(Stt with { Provider = provider, Language = language, Model = "selected-model" },
            "test.opus", audio, Token);
        Assert.Equal(new SpeechTranscript("Test", "de", null), result);
    }

    [Fact]
    public async Task UnwrapsNestedTranscriptionEnvelopesWithoutRewritingLiteralJson()
    {
        using var audio = Clip("fLaC");
        string literal = """{"point":"literal speech"}""";
        string text = literal;
        for (int i = 0; i < 4; i++) text = JsonSerializer.Serialize(new { text });
        using var client = Client((_, _) => Task.FromResult(Text(text)));
        Assert.Equal(literal, await client.TranscribeAsync(Stt, "test.flac", audio, Token));
    }

    [Theory]
    [InlineData(".mp3", "ID3", "audio/mpeg")]
    [InlineData(".mpga", "ID3", "audio/mpeg")]
    [InlineData(".mpeg", "ID3", "audio/mpeg")]
    [InlineData(".m4a", "~~~~ftypM4A ", "audio/mp4")]
    [InlineData(".mp4", "~~~~ftypisom", "audio/mp4")]
    [InlineData(".wav", "RIFFxxxxWAVE", "audio/wav")]
    [InlineData(".ogg", "OggS", "audio/ogg")]
    [InlineData(".oga", "OggS", "audio/ogg")]
    [InlineData(".opus", "OggS", "audio/ogg")]
    [InlineData(".flac", "fLaC", "audio/flac")]
    [InlineData(".caf", "caff", "audio/x-caf")]
    public async Task RecognizesInputContainersAndAliases(string extension, string marker, string expectedType)
    {
        using var source = Clip(marker);
        using var client = Client((request, _) =>
        {
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var file = Assert.Single(form, field => Name(field) == "file");
            Assert.Equal(expectedType, file.Headers.ContentType!.MediaType);
            return Task.FromResult(Text("""{"text":"ok"}"""));
        });
        Assert.Equal("ok", await client.TranscribeAsync(Stt, "clip" + extension, source, Token));
    }

    [Theory]
    [InlineData(".webm", "1A45DFA3", "audio/webm")]
    [InlineData(".mp3", "FFFB", "audio/mpeg")]
    [InlineData(".aac", "FFF1", "audio/aac")]
    public async Task MapsBinaryFrameSignaturesToTheExpectedMimeType(string extension, string hex, string mediaType)
    {
        using var source = new MemoryStream([.. Convert.FromHexString(hex), .. "fixture-marker"u8]);
        using var client = Client((request, _) =>
        {
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var file = Assert.Single(form, part => Name(part) == "file");
            Assert.Equal(mediaType, file.Headers.ContentType!.MediaType);
            return Task.FromResult(Text("""{"text":"ok"}"""));
        });
        Assert.Equal("ok", await client.TranscribeAsync(Stt, "note" + extension, source, Token));
    }

    [Theory]
    [InlineData("audio.wav", "not a wave")]
    [InlineData("audio.mp3", "OggS")]
    [InlineData("audio.ogg", "RIFFxxxxWAVE")]
    public async Task RejectsUnknownAndMismatchedContainersBeforeUpload(string file, string marker)
    {
        using var client = NoRequests();
        using var source = Clip(marker);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.TranscribeAsync(Stt, file, source, Token));
        Assert.True(source.CanRead);
    }

    [Fact]
    public async Task RejectsUnsupportedExtensionAndEmptyOrOversizedUnknownLengthSources()
    {
        using var client = NoRequests();
        using var unsupported = Clip();
        await Assert.ThrowsAsync<ArgumentException>(() => client.TranscribeAsync(Stt, "note.txt", unsupported, Token));
        Assert.Equal(0, unsupported.Position);
        using var empty = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.TranscribeAsync(Stt, "note.wav", empty, Token));
        using var endless = new EndlessStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.TranscribeAsync(Stt, "note.wav", endless, Token));
        Assert.Equal(SpeechClient.MaxAudioBytes + 1, endless.ReadCount);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[1]")]
    [InlineData("{")]
    [InlineData("{\"text\":false}")]
    [InlineData("{\"text\":\"one\",\"text\":\"two\"}")]
    [InlineData("{\"text\":\"unused\",\"error\":\"private-fixture-key\"}")]
    [InlineData("{\"detail\":\"private-fixture-key\"}")]
    public async Task ErrorEnvelopesNeverBecomeDictation(string payload)
    {
        using var audio = Clip();
        using var client = Client((_, _) => Task.FromResult(Text(payload)));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.TranscribeAsync(Stt, "test.wav", audio, Token));
        Assert.DoesNotContain(Key, error.ToString());
    }

    private static string Name(HttpContent part) => part.Headers.ContentDisposition!.Name!.Trim('"');

    private static async Task<Dictionary<string, List<string>>> FieldsAsync(MultipartFormDataContent form, CancellationToken token)
    {
        Dictionary<string, List<string>> fields = [];
        foreach (var part in form.Where(part => Name(part) != "file"))
        {
            if (!fields.TryGetValue(Name(part), out var values)) fields.Add(Name(part), values = []);
            values.Add(await part.ReadAsStringAsync(token));
        }
        return fields;
    }
}
