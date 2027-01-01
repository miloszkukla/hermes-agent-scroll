using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class FastModeWireTests
{
    [Theory]
    [InlineData(FastMode.Fast, 400)]
    [InlineData(FastMode.Auto, 422)]
    [InlineData(FastMode.Ultrafast, 429)]
    [InlineData(FastMode.Cold, 502)]
    [InlineData(FastMode.Fast, 503)]
    [InlineData(FastMode.Normal, 504)]
    public async Task TierFailureNeverRetriesDowngradesOrFallsBack(FastMode mode, int status)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var rejected = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent("""{"error":{"message":"unsupported stream_options fixture-key"}}""",
                Encoding.UTF8, "application/json")
        };
        rejected.Headers.Add("Retry-After", "1");
        rejected.Headers.Add("x-should-retry", "true");
        fixture.Add(rejected);
        fixture.AddJson(Reply(ProviderKind.ChatCompletions));
        int checks = 0;
        var options = Options(ProviderKind.ChatCompletions, new(mode, true) { BeforeDispatch = () => checks++ });
        var primary = new HttpChatProvider(client, options);
        var guarded = new FallbackChatProvider(primary, options.Model,
            [new(ProviderKind.ChatCompletions, "https://other.invalid", "alternate")],
            _ => throw new InvalidOperationException("Unexpected switch."),
            (_, _) => throw new InvalidOperationException("Unexpected fallback approval."));
        var events = new List<TokenUsage>();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            guarded.CompleteAsync(Prompt, Tools, _ => { }, events.Add, Token));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.DoesNotContain("fixture-key", error.Message);
        Assert.Equal(0, guarded.ActiveIndex);
        Assert.Equal(1, checks);
        Assert.Single(fixture.Requests);
        string requested = mode switch
        {
            FastMode.Normal or FastMode.Cold => "normal",
            FastMode.Ultrafast => "ultrafast",
            _ => "priority"
        };
        Assert.Equal(new TokenUsage(0, 0) { Tier = new(requested, null, true) }, Assert.Single(events));
    }

    [Fact]
    public async Task AnthropicZeroCapacityNeverSilentlyChangesARequestOrSubsequentRequests()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var rejected = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""
                {"error":{"message":"untrusted reason","usage":{"input_tokens":8,"output_tokens":1}}}
                """, Encoding.UTF8, "application/json")
        };
        rejected.Headers.Add("anthropic-fast-input-tokens-limit", "0");
        fixture.Add(rejected);
        fixture.AddJson(Metered(ProviderKind.Anthropic));
        var events = new List<TokenUsage>();
        var provider = new HttpChatProvider(client, Paid(ProviderKind.Anthropic));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.CompleteAsync(Prompt, Tools, _ => { }, events.Add, Token));
        Assert.Single(fixture.Requests);
        Assert.Equal(new TokenUsage(8, 1) { Tier = new("fast", null) }, Assert.Single(events));
        await provider.CompleteAsync(Prompt, [], _ => { }, events.Add, Token);
        Assert.Equal(2, events.Count);
        Assert.All(fixture.Requests, row => Assert.Equal("fast", row.Body.GetProperty("speed").GetString()));
    }

    [Theory]
    [InlineData("guard")]
    [InlineData("cancel-guard")]
    [InlineData("before")]
    [InlineData("invalid")]
    [InlineData("disposed")]
    public async Task NoChargeOrHttpCallBeforeDispatch(string failure)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var events = new List<TokenUsage>();
        int calls = 0;
        var window = new FastModeWindow(FastMode.Fast, false)
        {
            BeforeDispatch = () =>
            {
                calls++;
                if (failure == "guard") throw new InvalidOperationException("Route changed.");
                if (failure == "cancel-guard") stop.Cancel();
            }
        };
        var provider = new HttpChatProvider(client, Options(ProviderKind.ChatCompletions, window));
        if (failure == "disposed") client.Dispose();
        if (failure == "before") await stop.CancelAsync();
        ChatMessage[] prompt = failure == "invalid" ? [new("invalid-role", "private")] : Prompt;
        Task<ChatMessage> Send() => provider.CompleteAsync(prompt, [], _ => { }, events.Add, stop.Token);
        if (failure is "before" or "cancel-guard")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Send);
        else if (failure == "invalid")
            await Assert.ThrowsAsync<InvalidDataException>(Send);
        else if (failure == "disposed")
            await Assert.ThrowsAsync<ObjectDisposedException>(Send);
        else
            Assert.Equal("Route changed.", (await Assert.ThrowsAsync<InvalidOperationException>(Send)).Message);
        Assert.Empty(events);
        Assert.Empty(fixture.Requests);
        Assert.Equal(failure is "before" or "invalid" ? 0 : 1, calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADispatchWithNoReplyRemainsUnknownEvenOnAnExplicitAccountedCall(bool accounted)
    {
        int calls = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.NameResolutionError));
        }));
        var events = new List<TokenUsage>();
        var provider = new HttpChatProvider(client, Paid(ProviderKind.Responses));
        await Assert.ThrowsAsync<HttpRequestException>(() => accounted
            ? provider.CompleteAccountedAsync(Prompt, _ => { }, events.Add, Token)
            : provider.CompleteAsync(Prompt, [], _ => { }, events.Add, Token));
        Assert.Equal(1, calls);
        Assert.Equal(new TokenUsage(0, 0) { Tier = new("ultrafast", null, true) }, Assert.Single(events));
    }

    [Fact]
    public async Task ConcurrentInflightResponsesKeepTheirOwnDispatchedSpeedAndUsage()
    {
        var clock = new Clock();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler(async (message, token) =>
        {
            var json = JsonSerializer.Deserialize<JsonElement>(await message.Content!.ReadAsByteArrayAsync(token));
            bool fast = json.TryGetProperty("service_tier", out _);
            if (fast)
            {
                first.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            string payload = Reply(ProviderKind.Responses)[..^1] + (fast
                ? ""","service_tier":"priority","usage":{"input_tokens":7,"output_tokens":1}}"""
                : ""","service_tier":"default","usage":{"input_tokens":12,"output_tokens":5}}""");
            return new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }));
        var provider = new HttpChatProvider(client, Options(ProviderKind.Responses, new(FastMode.Auto, false, clock)));
        var early = new List<TokenUsage>();
        var late = new List<TokenUsage>();
        var pending = provider.CompleteAsync(Prompt, [], _ => { }, early.Add, timeout.Token);
        try
        {
            await first.Task.WaitAsync(timeout.Token);
            clock.Ticks = TimeSpan.FromMinutes(2).Ticks;
            await provider.CompleteAsync(Prompt, [], _ => { }, late.Add, timeout.Token);
            Assert.Empty(early);
        }
        finally { release.TrySetResult(); }
        await pending;
        Assert.Equal(new TokenUsage(7, 1) { Tier = new("priority", "priority") }, Assert.Single(early));
        Assert.Equal(new TokenUsage(12, 5) { Tier = new("normal", "default") }, Assert.Single(late));
    }
}
