using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Hermes.Cli.Tests;

public sealed class SpeechTests
{
    // Only a container signature for testing the transport. No captured voice or synthesized recording.
    private static readonly byte[] WaveHeader = "RIFF0000WAVE"u8.ToArray();

    [Fact]
    public async Task ExplicitFileCommandsUseIndependentRoutesAndPreserveActualContainer()
    {
        using var f = new CliFixture();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1));
        builder.Services.AddRouting();
        await using var server = builder.Build();
        string? filename = null, model = null, authorization = null;
        JsonElement synthesis = default;
        server.MapPost("/v1/audio/transcriptions", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            filename = form.Files.Single().FileName;
            model = form["model"].ToString();
            await context.Response.WriteAsJsonAsync(new { text = "Bonjour λ", language = "fr" }, context.RequestAborted);
        });
        server.MapPost("/v1/audio/speech", async (HttpContext context) =>
        {
            authorization = context.Request.Headers.Authorization.FirstOrDefault();
            synthesis = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            context.Response.ContentType = "audio/wav";
            await context.Response.Body.WriteAsync(WaveHeader, context.RequestAborted);
        });
        await server.StartAsync(f.Token);
        string url = server.Urls.Single() + "/v1";
        f.Profile.Save(f.Profile.Load() with
        {
            Transcription = new(url, "transcribe-local"),
            Speech = new("https://speech.example.test/v1", "other", "HERMES_CLI_TEST_MISSING_SECRET")
        });
        string audio = Path.Combine(f.Root, "personal-note.wav");
        string output = Path.Combine(f.Root, "result.mp3");
        await File.WriteAllBytesAsync(audio, WaveHeader, f.Token);
        var transcript = await f.Ok("transcribe", audio, "--json");
        Assert.Equal("Bonjour λ", transcript.Json.GetProperty("text").GetString());
        Assert.Equal("voice.wav", filename);
        Assert.Equal("transcribe-local", model);
        var result = await f.Ok("speak", "Merci", "--voice", "example", "--base-url", url,
            "--model", "speak-local", "--output", output, "--speed", "1.25", "--json");
        string actual = result.Json.GetProperty("path").GetString()!;
        Assert.Equal(Path.ChangeExtension(output, ".wav"), actual);
        Assert.Equal(WaveHeader, await File.ReadAllBytesAsync(actual, f.Token));
        Assert.False(File.Exists(output));
        Assert.Equal("Merci", synthesis.GetProperty("input").GetString());
        Assert.Equal(1.25, synthesis.GetProperty("speed").GetDouble());
        Assert.Equal("example", synthesis.GetProperty("voice").GetString());
        Assert.Null(authorization);
        Assert.Equal("other", f.Profile.Load().Speech!.Model);
        Assert.Empty(f.Requests);
        await server.StopAsync(f.Token);
    }

    [Fact]
    public async Task ValidationAndUploadFailuresPreserveExistingOutput()
    {
        using var f = new CliFixture();
        string input = Path.Combine(f.Root, "broken.wav");
        string destination = Path.Combine(f.Root, "transcript.md");
        await File.WriteAllBytesAsync(input, [0, 1, 2], f.Token);
        await File.WriteAllTextAsync(destination, "Keep this.", f.Token);
        f.Profile.Save(f.Profile.Load() with { Transcription = new("http://127.0.0.1:8000/v1", "fixture") });
        Assert.Equal(2, (await f.Run("transcribe", input, "--output", input)).Code);
        Assert.Equal(2, (await f.Run("transcribe", input, "--output", destination)).Code);
        Assert.NotEqual(0, (await f.Run("transcribe", input, "--output", destination, "--yes")).Code);
        Assert.Equal("Keep this.", await File.ReadAllTextAsync(destination, f.Token));
        Assert.Equal(2, (await f.Run("speak", "hello")).Code);
        Assert.Empty(f.Requests);
    }
}
