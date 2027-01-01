using System.Net;
using System.Text;
using static Hermes.Speech.Tests.SpeechFixture;

namespace Hermes.Speech.Tests;

public sealed class SynthesisTests
{
    [Fact]
    public async Task OpenAiUsesExplicitVoiceFormatSpeedAndInstructions()
    {
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Root + "/audio/speech", request.RequestUri!.AbsoluteUri);
            Assert.Equal(Key, request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("xi-api-key"));
            var body = await JsonAsync(request, token);
            Assert.Equal("fixture-tts", body.GetProperty("model").GetString());
            Assert.Equal("hello", body.GetProperty("input").GetString());
            Assert.Equal("chosen", body.GetProperty("voice").GetString());
            Assert.Equal("wav", body.GetProperty("response_format").GetString());
            Assert.Equal(1.25, body.GetProperty("speed").GetDouble());
            Assert.Equal("Steady", body.GetProperty("instructions").GetString());
            Assert.DoesNotContain(Key, body.GetRawText());
            return Binary("RIFFxxxxWAVE", "audio/wav");
        });
        var result = await client.SynthesizeAsync(Tts with
        {
            Voice = "chosen", Format = "wav", Speed = 1.25, Instructions = "Steady"
        }, "hello", Token);
        Assert.Equal(".wav", result.Extension);
        Assert.Equal("audio/wav", result.MediaType);
        Assert.StartsWith("RIFF", Encoding.ASCII.GetString(result.Data));
    }

    [Fact]
    public async Task CompatibleServiceUsesPortableDefaultAndReturnsObservedContainer()
    {
        using var client = Client(async (request, token) =>
        {
            var body = await JsonAsync(request, token);
            Assert.Equal("alloy", body.GetProperty("voice").GetString());
            Assert.Equal("mp3", body.GetProperty("response_format").GetString());
            Assert.False(body.TryGetProperty("instructions", out _));
            Assert.False(body.TryGetProperty("speed", out _));
            Assert.Null(request.Headers.Authorization);
            return Binary("fLaC", "audio/mpeg");
        }, _ => throw new InvalidOperationException("No key should be looked up."));
        var result = await client.SynthesizeAsync(Tts with { KeyVariable = null }, "hello", Token);
        Assert.Equal(".flac", result.Extension);
        Assert.Equal("audio/flac", result.MediaType);
    }

    [Theory]
    [InlineData("mp3", "mp3_44100_128", "ID3", ".mp3")]
    [InlineData("opus", "opus_48000_64", "OggS", ".ogg")]
    public async Task ElevenLabsSelectsVoiceAndOutputCodec(string format, string wire, string marker, string extension)
    {
        using var client = Client(async (request, token) =>
        {
            Assert.Equal($"{Root}/text-to-speech/voice_01?output_format={wire}", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal(Key, request.Headers.GetValues("xi-api-key").Single());
            var body = await JsonAsync(request, token);
            Assert.Equal("hello", body.GetProperty("text").GetString());
            Assert.Equal("eleven_v3", body.GetProperty("model_id").GetString());
            Assert.False(body.TryGetProperty("model", out _));
            return Binary(marker, "application/octet-stream");
        });
        var result = await client.SynthesizeAsync(Tts with
        {
            Provider = SpeechProvider.ElevenLabs, Voice = "voice_01", Model = "eleven_v3", Format = format
        }, "hello", Token);
        Assert.Equal(extension, result.Extension);
    }

    [Fact]
    public async Task XaiUsesDedicatedSpeechRequest()
    {
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(Root + "/tts", request.RequestUri!.AbsoluteUri);
            Assert.Equal(Key, request.Headers.Authorization?.Parameter);
            var body = await JsonAsync(request, token);
            Assert.Equal("hello", body.GetProperty("text").GetString());
            Assert.Equal("eve", body.GetProperty("voice_id").GetString());
            Assert.Equal("pl", body.GetProperty("language").GetString());
            Assert.Equal(0.9, body.GetProperty("speed").GetDouble());
            Assert.Equal("wav", body.GetProperty("output_format").GetProperty("codec").GetString());
            Assert.False(body.TryGetProperty("model", out _));
            return Binary("RIFFxxxxWAVE", "audio/wav");
        });
        var result = await client.SynthesizeAsync(Tts with
        {
            Provider = SpeechProvider.XAI, Format = "wav", Language = "pl", Speed = 0.9
        }, "hello", Token);
        Assert.Equal(".wav", result.Extension);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(422)]
    public async Task ExplicitOpusRejectionRetriesAsMp3OnlyOnSameEndpoint(int status)
    {
        List<string> formats = [];
        List<string> ids = [];
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(Root + "/audio/speech", request.RequestUri!.AbsoluteUri);
            var body = await JsonAsync(request, token);
            formats.Add(body.GetProperty("response_format").GetString()!);
            ids.Add(request.Headers.GetValues("x-idempotency-key").Single());
            return formats.Count == 1
                ? Text("""{"error":"unsupported response_format"}""", status: (HttpStatusCode)status)
                : Binary();
        });
        var result = await client.SynthesizeAsync(Tts with { Format = "ogg" }, "test", Token);
        Assert.Equal(["opus", "mp3"], formats);
        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(".mp3", result.Extension);
    }

    [Theory]
    [InlineData(307)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task FailuresNeverEchoProviderTextOrRetryOtherErrors(int code)
    {
        int calls = 0;
        using var client = Client((_, _) =>
        {
            calls++;
            var result = Text($$"""{"error":"{{Key}}"}""", status: (HttpStatusCode)code);
            result.Headers.Location = new Uri("https://redirect.invalid/");
            return Task.FromResult(result);
        });
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SynthesizeAsync(Tts with { Format = "opus" }, "private speech", Token));
        Assert.Equal((HttpStatusCode)code, failure.StatusCode);
        Assert.DoesNotContain(Key, failure.ToString());
        Assert.DoesNotContain("private speech", failure.ToString());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task EchoedFormatInAnUnrelatedFailureNeverTriggersARetry()
    {
        int calls = 0;
        using var client = Client((_, _) =>
        {
            calls++;
            return Task.FromResult(Text("""{"error":"unknown voice","request":{"response_format":"opus"}}""",
                status: HttpStatusCode.BadRequest));
        });
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SynthesizeAsync(Tts with { Format = "opus" }, "test", Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ClientResolvesEachCredentialAtDispatchAndDoesNotCarryHeadersBetweenRequests()
    {
        string key = "first-key";
        int lookups = 0;
        List<string?> sent = [];
        using var client = Client((request, _) =>
        {
            sent.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(Binary());
        }, name =>
        {
            Assert.Equal(KeyName, name);
            lookups++;
            return key;
        });
        await client.SynthesizeAsync(Tts, "a", Token);
        key = "replaced-key";
        await client.SynthesizeAsync(Tts, "b", Token);
        await client.SynthesizeAsync(Tts with { BaseUrl = "http://127.0.0.1:8000/v1", KeyVariable = null }, "c", Token);
        Assert.Equal(["first-key", "replaced-key", null], sent);
        Assert.Equal(2, lookups);
    }

    [Fact]
    public async Task TransportExceptionsDoNotEchoSecrets()
    {
        using var client = Client((_, _) => throw new HttpRequestException("Forbidden " + Key));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SynthesizeAsync(Tts, "sample", Token));
        Assert.DoesNotContain(Key, error.ToString());
    }

    [Theory]
    [InlineData("text/html", "<html>")]
    [InlineData("application/json", "{}")]
    [InlineData("audio/mpeg", "<html>")]
    [InlineData("audio/mpeg", "xxxxftypisom")]
    public async Task ContentHeadersCannotTurnUnrelatedDataIntoAnExport(string mediaType, string marker)
    {
        using var client = Client((_, _) => Task.FromResult(Binary(marker, mediaType)));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SynthesizeAsync(Tts, "hello", Token));
    }

    [Fact]
    public async Task RejectsInvalidTextWithoutTruncationOrNetworkDispatch()
    {
        using var client = NoRequests();
        foreach (var text in new[] { " ", "bad\0", new string('a', Tts.MaxTextLength + 1) })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => client.SynthesizeAsync(Tts, text, Token));
        Assert.Equal(4096, Tts.MaxTextLength);
        Assert.Equal(15000, (Tts with { Provider = SpeechProvider.XAI }).MaxTextLength);
        Assert.Equal(5000, (Tts with { Provider = SpeechProvider.ElevenLabs, Model = "eleven_v3" }).MaxTextLength);
    }
}
