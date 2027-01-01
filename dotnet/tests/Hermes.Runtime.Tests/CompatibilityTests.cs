using System.Net;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class CompatibilityTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SingleAttemptRequestsNeverResubmitEvenForCompatibility(HttpStatusCode status)
    {
        using var wire = new ProviderFixture();
        using var http = new HttpClient(wire, disposeHandler: false);
        wire.AddJson("""{"error":{"message":"Unknown field stream_options"}}""", status);
        wire.AddJson(Reply(ProviderKind.ChatCompletions));
        var provider = new HttpChatProvider(http, new ProviderOptions(ProviderKind.ChatCompletions,
            "https://example.test/api/v1", "model") { AllowRequestRetries = false });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.CompleteAsync(Prompt, [], _ => { }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(status, error.StatusCode);
        Assert.Single(wire.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"Unknown field stream_options"}}""")]
    [InlineData(HttpStatusCode.UnprocessableEntity, """{"detail":[{"loc":["body","stream_options"],"type":"extra_forbidden"}]}""")]
    public async Task StrictChatServersDropTheUsageExtensionOnlyOnThisRoute(HttpStatusCode status, string error)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(error, status);
        for (int i = 0; i < 3; i++)
            wire.AddJson(Reply(ProviderKind.ChatCompletions));
        var provider = wire.Provider(ProviderKind.ChatCompletions);
        for (int turn = 0; turn < 2; turn++)
            await provider.CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: TestContext.Current.CancellationToken);
        await wire.Provider(ProviderKind.ChatCompletions, "https://other.example.test/v1")
            .CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([true, false, false, true], wire.Requests.Select(r => r.Body.TryGetProperty("stream_options", out _)));
        Assert.All(wire.Requests, request =>
        {
            Assert.True(request.Body.GetProperty("stream").GetBoolean());
            Assert.Equal(1, request.Body.GetProperty("tools").GetArrayLength());
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "Stream not supported")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "unknown model")]
    [InlineData(HttpStatusCode.Unauthorized, "Unknown field stream_options")]
    public async Task DoesNotRetryUnrelatedErrors(HttpStatusCode status, string error)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(error, status);
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            wire.Provider(ProviderKind.ChatCompletions).SummarizeAsync("summarize", TestContext.Current.CancellationToken));
        Assert.Single(wire.Requests);
        Assert.Equal(status, exception.StatusCode);
    }

    [Theory]
    [InlineData("https://openrouter.ai/api/v1", "anthropic/claude-opus-4.6", "high", "verbosity", "high")]
    [InlineData("https://api.groq.com/openai/v1", "reasoner", "medium", "reasoning_effort", "default")]
    [InlineData("https://api.deepseek.com/v1", "deepseek-v4-pro", "xhigh", "reasoning_effort", "max")]
    [InlineData("https://api.deepseek.com/v1", "deepseek-flash", "minimal", "reasoning_effort", "low")]
    [InlineData("https://api.groq.com.example.test/openai/v1", "reasoner", "medium", "reasoning_effort", "medium")]
    public async Task UsesEndpointSpecificEffortVocabulary(string endpoint, string model, string effort, string key, string value)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Reply(ProviderKind.ChatCompletions));
        await wire.Provider(ProviderKind.ChatCompletions, endpoint, model, effort)
            .SummarizeAsync("summary", TestContext.Current.CancellationToken);
        var payload = Assert.Single(wire.Requests).Body;
        Assert.Equal(value, payload.GetProperty(key).GetString());
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434/v1", true)]
    [InlineData("http://localhost:1234/v1", false)]
    public async Task SendsOllamaFlagOnlyToOllama(string endpoint, bool ollama)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Reply(ProviderKind.ChatCompletions));
        await wire.Provider(ProviderKind.ChatCompletions, endpoint, "test", "none")
            .SummarizeAsync("summary", TestContext.Current.CancellationToken);
        var payload = Assert.Single(wire.Requests).Body;
        Assert.Equal("none", payload.GetProperty("reasoning_effort").GetString());
        Assert.Equal(ollama, payload.TryGetProperty("think", out var think));
        if (ollama)
            Assert.False(think.GetBoolean());
    }

    [Fact]
    public async Task RejectsAmbiguousToolInputsBeforeApproval()
    {
        using var wire = new ProviderFixture();
        wire.AddJson("""
            {"choices":[{"message":{"tool_calls":[{"id":"a","function":{"name":"read_file","arguments":"{\"name\":\"a\",\"name\":\"b\"}"}}]}}]}
            """);
        wire.AddJson(Reply(ProviderKind.ChatCompletions));
        int executed = 0;
        var stored = new List<ChatMessage>();
        await new AgentLoop(wire.Provider(ProviderKind.ChatCompletions)).RunAsync(Prompt, Tools,
            (_, _) => { executed++; return Task.FromResult(new ToolResult("unexpected")); },
            row => { stored.Add(row); return Task.CompletedTask; }, _ => { },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, executed);
        Assert.True(stored[1].IsError);
        Assert.Equal("a", stored[1].ToolCallId);
    }
}
