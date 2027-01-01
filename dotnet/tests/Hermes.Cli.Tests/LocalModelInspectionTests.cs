using Hermes.LocalModels.Tests;

namespace Hermes.Cli.Tests;

public sealed class LocalModelInspectionTests
{
    [Fact]
    public async Task InspectionNeedsNoProfileAndEmitsOnlySelectedMetadata()
    {
        using var f = new CliFixture();
        var home = Path.Combine(f.Root, "unused profile");
        string path = Path.Combine(f.Workspace, "private filename.gguf");
        byte[] bytes = GgufFixture.Model(name: "Small fixture");
        File.WriteAllBytes(path, bytes);
        using var output = new StringWriter();
        using var log = new StringWriter();
        int code = await f.App(TextReader.Null, output, log).RunAsync(
            ["--home", home, "local", "inspect", path, "--json"], f.Token);
        var result = new CliResult(code, output.ToString(), log.ToString());
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        var json = result.Json;
        Assert.StartsWith("gguf-llama-", json.GetProperty("model").GetString());
        Assert.Equal(4096, json.GetProperty("contextLength").GetInt32());
        Assert.Equal(1024, json.GetProperty("outputTokens").GetInt32());
        var header = json.GetProperty("header");
        Assert.Equal(3, header.GetProperty("version").GetInt32());
        Assert.Equal("llama", header.GetProperty("architecture").GetString());
        Assert.Equal("Small fixture", header.GetProperty("name").GetString());
        Assert.Equal(bytes.Length, header.GetProperty("fileBytes").GetInt64());
        Assert.Equal(1, header.GetProperty("tensorCount").GetInt32());
        Assert.Equal(4, header.GetProperty("blockCount").GetInt32());
        Assert.False(header.TryGetProperty("layers", out _));
        Assert.True(json.GetProperty("hardware").GetProperty("logicalProcessors").GetInt32() >= 1);
        Assert.Equal(4096, json.GetProperty("fit").GetProperty("context").GetInt32());
        Assert.DoesNotContain(f.Root, result.Out);
        Assert.DoesNotContain(Path.GetFileName(path), result.Out);
        Assert.False(Directory.Exists(home));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task InspectionReportsUnsupportedContextWithoutReplacingTheExplicitRequest()
    {
        using var f = new CliFixture();
        string path = Path.Combine(f.Workspace, "sample.gguf");
        File.WriteAllBytes(path, GgufFixture.Model());
        var result = await f.Ok("local", "inspect", path, "--context-window", "8192", "--format", "json");
        var json = result.Json;
        Assert.Equal(8192, json.GetProperty("contextLength").GetInt32());
        Assert.Equal(4096, json.GetProperty("header").GetProperty("contextLength").GetInt32());
        Assert.Equal("UnsupportedContext", json.GetProperty("fit").GetProperty("state").GetString());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task TextReportIncludesTheAdvisoryAndRedactsSensitiveMetadata()
    {
        using var f = new CliFixture();
        string path = Path.Combine(f.Workspace, "tiny.gguf");
        File.WriteAllBytes(path, GgufFixture.Model(name: "api_key=synthetic-text-value"));
        var result = await f.Ok("local", "inspect", path);
        Assert.Contains("GGUF v3", result.Out);
        Assert.Contains("CPU estimate", result.Out);
        Assert.Contains("budget", result.Out);
        Assert.DoesNotContain("synthetic-text-value", result.Out);
        Assert.DoesNotContain(path, result.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task MalformedWeightsNeverProduceAReportOrStartAProvider()
    {
        using var f = new CliFixture();
        string path = Path.Combine(f.Workspace, "broken.gguf");
        File.WriteAllBytes(path, "GGUF"u8.ToArray());
        var result = await f.Run("local", "inspect", path, "--json");
        Assert.NotEqual(0, result.Code);
        Assert.Empty(result.Out);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("--yes")]
    [InlineData("--interactive")]
    [InlineData("--query", "prompt")]
    [InlineData("--query-file", "prompt.md")]
    [InlineData("--attach", "note.md")]
    [InlineData("--skills", "check-build")]
    [InlineData("--resume", "latest")]
    [InlineData("--model", "different")]
    [InlineData("--provider", "custom")]
    [InlineData("--base-url", "http://127.0.0.1:8080/v1")]
    [InlineData("--key-variable", "UNUSED_KEY")]
    [InlineData("--port", "8080")]
    [InlineData("--access", "ask")]
    [InlineData("--gateway")]
    [InlineData("--json")]
    [InlineData("--quiet")]
    [InlineData("--context-window", "32")]
    [InlineData("--output-tokens", "0")]
    [InlineData("--", "--host")]
    [InlineData("unattended prompt")]
    public async Task LaunchOptionsAreAnExplicitAllowlist(params string[] options)
    {
        using var f = new CliFixture();
        var result = await f.RunWith("yes\nhello\n", true,
            ["local", "chat", "model.gguf", "--executable", Path.Combine(f.Workspace, "llama-server"), .. options]);
        Assert.Equal(2, result.Code);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("../weights.gguf")]
    [InlineData("link/../weights.gguf")]
    [InlineData(@"\\host\share\weights.gguf")]
    public async Task RelativeParentSegmentsAndNetworkPathsAreRejectedBeforeNormalization(string file)
    {
        using var f = new CliFixture();
        var result = await f.Run("local", "inspect", file);
        Assert.Equal(2, result.Code);
        Assert.Contains("parent segments or network prefixes", result.Error);
        Assert.Empty(result.Out);
    }

    [Fact]
    public async Task EngineIsNeverResolvedFromTheWorkingDirectoryOrPath()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("y\n", true, "local", "chat", "./weights.gguf", "--executable", "llama-server");
        Assert.Equal(2, result.Code);
        Assert.Contains("absolute path", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("local", "chat", "model.gguf")]
    [InlineData("local", "chat", "model.gguf", "--executable", "llama-server")]
    [InlineData("local", "inspect", "model.gguf", "--executable", "llama-server")]
    [InlineData("local", "inspect", "model.gguf", "extra.gguf")]
    [InlineData("local", "inspect", "model.gguf", "--output-tokens", "512")]
    [InlineData("local", "start", "model.gguf", "--executable", "llama-server")]
    public async Task InvalidSyntaxAndRedirectedLaunchAreRejectedBeforeTouchingAProfile(params string[] args)
    {
        using var f = new CliFixture();
        using var input = new StringReader("yes\n/quit\n");
        using var diagnostics = new StringWriter();
        var home = Path.Combine(f.Root, "unused profile");
        int code = await f.App(input, TextWriter.Null, diagnostics).RunAsync(["--home", home, .. args], f.Token);
        Assert.Equal(2, code);
        Assert.DoesNotContain("Allow once?", diagnostics.ToString());
        Assert.False(Directory.Exists(home));
        Assert.Empty(f.Requests);
    }
}
