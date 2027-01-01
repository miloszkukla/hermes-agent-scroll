using System.Net;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Images.Tests;

public sealed class ImageGeneratorTests : ImageFixture
{
    [Fact]
    public void SchemaAdvertisesOnlyTextToImageAndNoProviderOverrides()
    {
        Assert.Equal("image_generate", ImageGenerator.Definition.Name);
        var schema = JsonSerializer.Deserialize<JsonElement>(ImageGenerator.Definition.ParametersJson);
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["prompt"], schema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(["prompt", "aspect_ratio"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void OperatorSettingsAllowHttpsOrLoopbackAndRequireAnEnvironmentVariableName()
    {
        foreach (var url in new[] { "https://images.example.invalid/v1", "http://localhost:9000/v1", "http://[::1]:8080", "http://127.0.0.1" })
            (Options with { BaseUrl = url }).Validate();
        foreach (var url in new[] { "", "file:///image", "http://images.example.invalid", "http://localhost.example.invalid",
                     "https://person@domain.test", "https://host.test/v1?token=mock", "https://host.test/#fragment",
                     "https://host.test/path\n", "https://host.test\\path" })
            Assert.Throws<ArgumentException>(() => (Options with { BaseUrl = url }).Validate());
        Assert.Throws<ArgumentException>(() => (Options with { Model = "invalid\nmodel" }).Validate());
        Assert.Throws<ArgumentException>(() => (Options with { KeyVariable = Key }).Validate());
        Assert.Throws<ArgumentException>(() => (Options with { Quality = "other" }).Validate());
        Assert.Throws<ArgumentException>(() => (Options with { TimeoutSeconds = 0 }).Validate());
        Assert.Throws<ArgumentException>(() => (Options with { TimeoutSeconds = 601 }).Validate());
    }

    [Theory]
    [InlineData(null, "landscape", "1536x1024")]
    [InlineData("square", "square", "1024x1024")]
    [InlineData(" Portrait ", "portrait", "1024x1536")]
    public async Task ApprovalPrecedesCredentialAndOneBoundedRequest(string? input, string aspect, string size)
    {
        var events = new List<string>();
        var options = Options with { KeyVariable = "FIXTURE_IMAGE_KEY", Quality = "medium", TimeoutSeconds = 45 };
        var fixture = new FixtureHandler(async (message, token) =>
        {
            events.Add("request");
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal("https://images.example.invalid/v1/images/generations", message.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", message.Headers.Authorization?.Scheme);
            Assert.Equal(Key, message.Headers.Authorization?.Parameter);
            Assert.Equal("application/json", message.Content!.Headers.ContentType?.MediaType);
            var body = JsonSerializer.Deserialize<JsonElement>(await message.Content.ReadAsStringAsync(token));
            Assert.Equal(5, body.EnumerateObject().Count());
            Assert.Equal(options.Model, body.GetProperty("model").GetString());
            Assert.Equal(Prompt, body.GetProperty("prompt").GetString());
            Assert.Equal(size, body.GetProperty("size").GetString());
            Assert.Equal("medium", body.GetProperty("quality").GetString());
            Assert.Equal(1, body.GetProperty("n").GetInt32());
            Assert.False(body.TryGetProperty("response_format", out _));
            return Success();
        });
        using var generator = Generator(fixture, name =>
        {
            events.Add("key");
            Assert.Equal("FIXTURE_IMAGE_KEY", name);
            return Key;
        });
        var result = await generator.ExecuteAsync(options, Command(input), (request, _) =>
        {
            events.Add("approval");
            Assert.Equal("image_generate", request.ToolName);
            Assert.Contains("may incur charges", request.Details);
            Assert.Contains("https://images.example.invalid/v1/images/generations", request.Details);
            Assert.Contains(options.Model, request.Details);
            Assert.Contains("Environment variable FIXTURE_IMAGE_KEY", request.Details);
            Assert.Contains($"{aspect}, {size}, quality medium", request.Details);
            Assert.Contains("45 seconds", request.Details);
            Assert.Contains("cache/generated/images/", request.Details);
            Assert.EndsWith(Prompt, request.Details);
            Assert.DoesNotContain(Key, request.Details);
            Assert.False(Directory.Exists(Home));
            return Task.FromResult(true);
        }, Token);
        var output = Result(result);
        Assert.Equal(["approval", "key", "request"], events);
        Assert.Equal(1, fixture.Calls);
        Assert.Null(result.Attachments);
        foreach (var secret in new[] { Key, Prompt, Home, Pixel, "private provider data" })
            Assert.DoesNotContain(secret, result.Content);
        Assert.True(output.GetProperty("success").GetBoolean());
        Assert.Equal(aspect, output.GetProperty("aspect_ratio").GetString());
        Assert.Equal(size, output.GetProperty("size").GetString());
        Assert.Equal(1, output.GetProperty("width").GetInt32());
        Assert.Equal(1, output.GetProperty("height").GetInt32());
        Assert.Equal("image/png", output.GetProperty("media_type").GetString());
        var id = output.GetProperty("image").GetString()!;
        Assert.Matches(@"^cache/generated/images/image-[a-f0-9]{32}\.png$", id);
        Assert.Equal(id, Assert.Single(generator.List()));
        var path = Path.Join(Home, id);
        Assert.Equal(output.GetProperty("bytes").GetInt32(), new FileInfo(path).Length);
        Assert.Equal("image/png", generator.Read(id).MediaType);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task CompatibleEndpointCanRequestBase64WithoutAnyOtherImplicitParameters()
    {
        var options = Options with { RequestBase64 = true, BaseUrl = "http://127.0.0.1:8080/api/images/generations/" };
        var fixture = new FixtureHandler(async (message, token) =>
        {
            Assert.Null(message.Headers.Authorization);
            Assert.Equal("http://127.0.0.1:8080/api/images/generations", message.RequestUri!.AbsoluteUri);
            var body = JsonSerializer.Deserialize<JsonElement>(await message.Content!.ReadAsStringAsync(token));
            Assert.Equal("b64_json", body.GetProperty("response_format").GetString());
            Assert.False(body.TryGetProperty("quality", out _));
            return Success();
        });
        using var generator = Generator(fixture);
        Result(await generator.ExecuteAsync(options, Command(), Allow, Token));
        Assert.Equal(1, fixture.Calls);
    }

    [Fact]
    public async Task DeniedOrUnavailableApprovalNeverReadsAKeySendsARequestOrWritesFiles()
    {
        var reads = 0;
        var fixture = new FixtureHandler();
        using var generator = Generator(fixture, _ => { reads++; return Key; });
        var options = Options with { KeyVariable = "FIXTURE_KEY" };
        Assert.True((await generator.ExecuteAsync(options, Command(), null, Token)).IsError);
        var denied = await generator.ExecuteAsync(options, Command(), (_, _) => Task.FromResult(false), Token);
        Assert.True(denied.IsError);
        Assert.Contains("declined", denied.Content);
        Assert.Equal(0, reads);
        Assert.Equal(0, fixture.Calls);
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"prompt":""}""")]
    [InlineData("""{"prompt":"a","prompt":"b"}""")]
    [InlineData("""{"prompt":"a","model":"different"}""")]
    [InlineData("""{"prompt":"a","n":10}""")]
    [InlineData("""{"prompt":"a","output_path":"elsewhere"}""")]
    [InlineData("""{"prompt":"a","image_url":"https://other.invalid"}""")]
    [InlineData("""{"prompt":"a","aspect_ratio":"wide"}""")]
    [InlineData("""{"prompt":"\u001b[1m"}""")]
    [InlineData("""{"prompt":"\u200B"}""")]
    public async Task InvalidOrUnexpectedToolArgumentsFailBeforeApproval(string input)
    {
        var approvals = 0;
        var fixture = new FixtureHandler();
        using var generator = Generator(fixture);
        var result = await generator.ExecuteAsync(Options, new ToolCall("id", "image_generate", input), (_, _) =>
        {
            approvals++;
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.Equal(0, approvals);
        Assert.Equal(0, fixture.Calls);
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bad\nkey")]
    [InlineData("offline")]
    public async Task MissingInvalidOrRepeatedCredentialsFailBeforeTransport(string? value)
    {
        var fixture = new FixtureHandler();
        using var generator = Generator(fixture, _ => value);
        var result = await generator.ExecuteAsync(Options with { KeyVariable = "MOCK_IMAGE_KEY" }, Command(), Allow, Token);
        Assert.True(result.IsError);
        if (value != null) Assert.DoesNotContain(value, result.Content);
        Assert.Equal(0, fixture.Calls);
        Assert.False(Directory.Exists(Home));
    }
}
