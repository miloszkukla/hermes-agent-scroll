using System.Text.Json;
using System.Text.Json.Serialization;
using static Hermes.Speech.Tests.SpeechFixture;

namespace Hermes.Speech.Tests;

public sealed class OptionsTests
{
    [Theory]
    [InlineData("")]
    [InlineData("example.invalid")]
    [InlineData("file:///tmp/speech")]
    [InlineData("http://speech.example.invalid/v1")]
    [InlineData("https://user:pass@example.invalid/v1")]
    [InlineData("https://example.invalid/v1?api_key=bad")]
    [InlineData("https://example.invalid/v1#bad")]
    [InlineData("https://example.invalid\\@attacker.invalid")]
    public void InvalidEndpointIsRejectedLocally(string baseUrl)
    {
        var options = Stt with { BaseUrl = baseUrl };
        Assert.Throws<ArgumentException>(() => options.Validate(false));
        Assert.Throws<ArgumentException>(() => options.Validate(true));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/v1")]
    [InlineData("http://[::1]:8080/v1")]
    [InlineData("http://localhost:9000")]
    [InlineData("https://speech.example.invalid/api/v1/")]
    public void ValidationAcceptsExplicitProviderRootsWithoutReadingCredentials(string baseUrl)
    {
        var options = Stt with { BaseUrl = baseUrl, KeyVariable = "UNCONFIGURED_STT_KEY" };
        options.Validate(false);
    }

    [Fact]
    public void RejectsInvalidRoutingAndSynthesisControls()
    {
        foreach (var options in new[]
        {
            Tts with { KeyVariable = "literal key" }, Tts with { Model = " " },
            Tts with { Provider = (SpeechProvider)777 }, Tts with { Speed = double.NaN },
            Tts with { Speed = 4.1 }, Tts with { Speed = 0.1 }, Tts with { TimeoutSeconds = 0 },
            Tts with { TimeoutSeconds = 601 }, Tts with { Format = "../../x" },
            Tts with { Format = null! }, Tts with { Voice = "\r\nheader" },
            Tts with { Instructions = new string('x', 4097) },
            Tts with { Provider = SpeechProvider.ElevenLabs, Voice = "../a" },
            Tts with { Provider = SpeechProvider.ElevenLabs, Voice = null },
            Tts with { Provider = SpeechProvider.ElevenLabs, Voice = "a", Format = "wav" },
            Tts with { Provider = SpeechProvider.XAI, Format = "ogg" },
            Tts with { Provider = SpeechProvider.XAI, Speed = 2 }
        })
            Assert.Throws<ArgumentException>(() => options.Validate(true));
        Assert.Throws<ArgumentException>(() => (Stt with { Language = "en,fr" }).Validate(false));
        Assert.Throws<ArgumentException>(() => (Stt with { Language = "pl\ninjection" }).Validate(false));
        Assert.Throws<ArgumentException>(() => (Stt with { Prompt = new string('x', 4097) }).Validate(false));
        Assert.Throws<ArgumentException>(() => (Stt with { Provider = SpeechProvider.XAI, Prompt = "unsupported" }).Validate(false));
    }

    [Fact]
    public void PreferencesRoundTripOnlySerializableConfiguration()
    {
        var settings = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };
        var options = Tts with { Instructions = "private direction", Format = "opus" };
        string json = JsonSerializer.Serialize(options, settings);
        Assert.Contains("\"provider\":\"OpenAI\"", json);
        Assert.Contains("\"keyVariable\":\"FIXTURE_SPEECH_KEY\"", json);
        Assert.DoesNotContain("fileExtension", json);
        Assert.DoesNotContain("maxTextLength", json);
        Assert.DoesNotContain(Key, json);
        Assert.DoesNotContain("private direction", options.ToString());
        Assert.Equal(options, JsonSerializer.Deserialize<SpeechOptions>(json, settings));
        Assert.Equal(".ogg", options.FileExtension);
        Assert.Equal(".mp3", Tts.FileExtension);
    }

    [Fact]
    public async Task MissingOrUnusableSecretsStopBeforeReadingSource()
    {
        foreach (string? secret in new[] { null, " ", "header\ninjection", "two words" })
        {
            using var client = Client((_, _) => throw new Exception("Unexpected dispatch."), _ => secret);
            using var source = new BlockingStream();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.TranscribeAsync(Stt, "note.wav", source, Token));
            Assert.False(source.Reading.Task.IsCompleted);
            Assert.DoesNotContain("injection", error.ToString());
        }
    }
}
