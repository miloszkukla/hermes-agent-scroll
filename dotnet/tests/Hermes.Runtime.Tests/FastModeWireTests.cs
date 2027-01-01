using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class FastModeWireTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("Use the monotonic clock.");
    }

    private static ProviderOptions Options(ProviderKind kind, FastModeWindow? window) =>
        new(kind, kind == ProviderKind.Anthropic ? "https://api.anthropic.com" : "https://api.openai.com/v1",
            kind == ProviderKind.Anthropic ? "claude-opus-5" : "gpt-6.1-sol", "fixture-key") { FastWindow = window };

    private static string Event(string json) => "data: " + json.Replace("\n", "\ndata: ") + "\n\n";

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, FastMode.Fast, "priority")]
    [InlineData(ProviderKind.Responses, FastMode.Ultrafast, "ultrafast")]
    [InlineData(ProviderKind.Anthropic, FastMode.Fast, "fast")]
    [InlineData(ProviderKind.Anthropic, FastMode.Normal, "normal")]
    [InlineData(ProviderKind.Responses, FastMode.Normal, "normal")]
    public async Task StaticModesPreserveTheReviewedBodyExceptForTheirOwnWireFields(ProviderKind kind,
        FastMode mode, string requested)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var clock = new Clock();
        int guards = 0;
        var window = new FastModeWindow(mode, true, clock) { BeforeDispatch = () => guards++ };
        Assert.Equal(mode, window.Mode);
        var options = Options(kind, window) with
        {
            Model = kind == ProviderKind.Anthropic ? "anthropic/claude-opus-5.5" : "openai/gpt-6.1-sol-900k"
        };
        var tiered = new HttpChatProvider(client, options);
        var regular = new HttpChatProvider(client, options with { FastWindow = null });
        clock.Ticks = TimeSpan.FromDays(1).Ticks;
        fixture.AddJson("""{"data":[{"id":"catalog-entry"}]}""");
        fixture.AddJson(Reply(kind));
        fixture.AddJson(Reply(kind));
        Assert.Equal(["catalog-entry"], await tiered.ListModelsAsync(Token));
        Assert.Equal(0, guards);
        var usage = new List<TokenUsage>();
        await tiered.CompleteAsync(Prompt, Tools, _ => { }, usage.Add, Token);
        await regular.CompleteAsync(Prompt, Tools, _ => { }, usage.Add, Token);
        Assert.Equal(1, guards);
        Assert.Equal(new ServiceTierUsage(requested, null, true), Assert.Single(usage).Tier);
        Assert.Equal(3, fixture.Requests.Count);
        var (url, headers, body) = fixture.Requests[1];
        Assert.Equal(HttpChatProvider.GenerationEndpoint(options), url);
        Assert.Equal(options.Model, body.GetProperty("model").GetString());
        var normal = fixture.Requests[2];
        var baseline = normal.Body;
        foreach (var value in baseline.EnumerateObject())
            Assert.Equal(value.Value.GetRawText(), body.GetProperty(value.Name).GetRawText());
        Assert.False(normal.Headers.Contains("anthropic-beta"));
        Assert.False(fixture.Requests[0].Headers.Contains("anthropic-beta"));
        Assert.False(baseline.TryGetProperty("service_tier", out _));
        Assert.False(baseline.TryGetProperty("speed", out _));
        Assert.Equal(baseline.EnumerateObject().Count() + (mode == FastMode.Normal ? 0 : 1), body.EnumerateObject().Count());
        if (requested == "fast")
        {
            Assert.Equal("fast", body.GetProperty("speed").GetString());
            Assert.Equal("fast-mode-2026-02-01", Assert.Single(headers.GetValues("anthropic-beta")));
            Assert.Equal("2023-06-01", Assert.Single(headers.GetValues("anthropic-version")));
        }
        else
        {
            Assert.False(headers.Contains("anthropic-beta"));
            if (requested != "normal") Assert.Equal(requested, body.GetProperty("service_tier").GetString());
        }
    }

    [Theory]
    [InlineData(ProviderKind.Responses, FastMode.Auto, true)]
    [InlineData(ProviderKind.ChatCompletions, FastMode.Auto, false)]
    [InlineData(ProviderKind.Anthropic, FastMode.Auto, false)]
    [InlineData(ProviderKind.ChatCompletions, FastMode.Cold, true)]
    [InlineData(ProviderKind.Anthropic, FastMode.Cold, false)]
    public async Task WindowIsMonotonicAndExclusiveAtSixtySeconds(ProviderKind kind, FastMode mode, bool history)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var clock = new Clock { Ticks = 321 };
        var window = new FastModeWindow(mode, history, clock);
        var provider = new HttpChatProvider(client, Options(kind, window));
        long end = clock.Ticks + TimeSpan.FromSeconds(60).Ticks;
        var usage = new List<TokenUsage>();
        foreach (var time in new[] { clock.Ticks, end - 1, end, end + 1, end - 1 })
        {
            clock.Ticks = time;
            fixture.AddJson(Reply(kind));
            await provider.CompleteAsync(Prompt, [], _ => { }, usage.Add, Token);
        }
        var fresh = new HttpChatProvider(client, Options(kind, new(mode, history, clock)));
        fixture.AddJson(Reply(kind));
        await fresh.CompleteAsync(Prompt, [], _ => { }, usage.Add, Token);
        Assert.Equal(6, usage.Count);
        for (int i = 0; i < usage.Count; i++)
        {
            bool open = (mode != FastMode.Cold || !history) && i is 0 or 1 or 5;
            bool anthropic = kind == ProviderKind.Anthropic;
            var (_, headers, body) = fixture.Requests[i];
            Assert.Equal(open && anthropic, headers.Contains("anthropic-beta"));
            Assert.Equal(open && anthropic, body.TryGetProperty("speed", out _));
            Assert.Equal(open && !anthropic, body.TryGetProperty("service_tier", out _));
            Assert.Equal(!open ? "normal" : anthropic ? "fast" : "priority", usage[i].Tier?.Requested);
        }
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    public async Task TimeSpentCheckingTheRouteCountsTowardTheWindow(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var clock = new Clock();
        var window = new FastModeWindow(FastMode.Auto, false, clock)
        {
            BeforeDispatch = () => clock.Ticks = TimeSpan.FromSeconds(60).Ticks
        };
        fixture.AddJson(Reply(kind));
        var events = new List<TokenUsage>();
        await new HttpChatProvider(client, Options(kind, window)).CompleteAsync(Prompt, Tools, _ => { }, events.Add, Token);
        var (_, headers, body) = Assert.Single(fixture.Requests);
        Assert.False(headers.Contains("anthropic-beta"));
        Assert.False(body.TryGetProperty("speed", out _));
        Assert.False(body.TryGetProperty("service_tier", out _));
        Assert.Equal("normal", Assert.Single(events).Tier?.Requested);
    }

    [Fact]
    public async Task ToolRoundsShareOneWindowAndEachPhysicalGenerationHasItsOwnReceipt()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var clock = new Clock();
        int checkedRoutes = 0;
        var window = new FastModeWindow(FastMode.Cold, false, clock) { BeforeDispatch = () => checkedRoutes++ };
        var provider = new HttpChatProvider(client, Options(ProviderKind.ChatCompletions, window));
        fixture.AddJson("""
            {"choices":[{"message":{"tool_calls":[{"id":"call","function":{"name":"read_file","arguments":"{}"}}]},
              "finish_reason":"tool_calls"}],"usage":{"prompt_tokens":7,"completion_tokens":2},"service_tier":"priority"}
            """);
        fixture.AddJson("""
            {"choices":[{"message":{"content":"Finished."},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":16,"completion_tokens":4},"service_tier":"default"}
            """);
        var usage = new List<TokenUsage>();
        var output = await new AgentLoop(provider).RunAsync(Prompt, Tools, (_, _) =>
        {
            clock.Ticks = TimeSpan.FromSeconds(70).Ticks;
            return Task.FromResult(new ToolResult("data"));
        }, _ => Task.CompletedTask, _ => { }, onUsage: usage.Add, cancellationToken: Token);
        Assert.Equal("Finished.", output.Content);
        Assert.Equal(2, checkedRoutes);
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Equal("priority", fixture.Requests[0].Body.GetProperty("service_tier").GetString());
        Assert.False(fixture.Requests[1].Body.TryGetProperty("service_tier", out _));
        Assert.Equal([new TokenUsage(7, 2) { Tier = new("priority", "priority") },
            new TokenUsage(16, 4) { Tier = new("normal", "default") }], usage);
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    public async Task OnlyGrokFourPointSixReceivesPriorityOnXai(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var options = new ProviderOptions(kind, "https://api.x.ai/v1", "grok-4.6-preview") { FastWindow = new(FastMode.Fast, false) };
        fixture.AddJson(Reply(kind));
        await new HttpChatProvider(client, options).CompleteAsync(Prompt, [], _ => { }, cancellationToken: Token);
        var (_, headers, body) = Assert.Single(fixture.Requests);
        Assert.Equal("priority", body.GetProperty("service_tier").GetString());
        Assert.False(body.TryGetProperty("speed", out _));
        Assert.False(headers.Contains("anthropic-beta"));
    }
}
