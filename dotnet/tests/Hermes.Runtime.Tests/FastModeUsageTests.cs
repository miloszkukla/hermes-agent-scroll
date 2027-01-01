using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class FastModeWireTests
{
    private static ProviderOptions Paid(ProviderKind kind) =>
        Options(kind, new(kind == ProviderKind.Anthropic ? FastMode.Fast : FastMode.Ultrafast, false));

    private static string Metered(ProviderKind kind) => Reply(kind)[..^1] + (kind switch
    {
        ProviderKind.Anthropic =>
            ""","usage":{"input_tokens":8,"cache_read_input_tokens":3,"cache_creation_input_tokens":2,"output_tokens":5,"speed":"fast"}}""",
        ProviderKind.ChatCompletions =>
            ""","usage":{"prompt_tokens":13,"completion_tokens":5,"prompt_tokens_details":{"cached_tokens":3}},"service_tier":"default"}""",
        _ => ""","usage":{"input_tokens":13,"output_tokens":5,"input_tokens_details":{"cached_tokens":3}},"service_tier":"priority"}"""
    });

    private static string StreamStart(ProviderKind kind) => kind switch
    {
        ProviderKind.ChatCompletions => Event("""
            {"service_tier":"default","choices":[{"index":0,"delta":{"content":"shown"}}],
             "usage":{"prompt_tokens":13,"completion_tokens":2,"cached_tokens":3}}
            """),
        ProviderKind.Responses =>
            Event("""{"type":"response.in_progress","response":{"service_tier":"priority","usage":{"input_tokens":13,"output_tokens":2,"input_tokens_details":{"cached_tokens":3}}}}""") +
            Event("""{"type":"response.output_text.delta","output_index":0,"content_index":0,"delta":"shown"}"""),
        _ =>
            Event("""{"type":"message_start","message":{"usage":{"input_tokens":8,"cache_read_input_tokens":3,"cache_creation_input_tokens":2,"output_tokens":2,"speed":"fast","service_tier":"standard"}}}""") +
            Event("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"shown"}}""")
    };

    private static string StreamFinish(ProviderKind kind) => kind switch
    {
        ProviderKind.ChatCompletions => Event("""{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""") +
            Event("""{"choices":[],"usage":{"prompt_tokens":13,"completion_tokens":5,"cached_tokens":3}}""") + Event("[DONE]"),
        ProviderKind.Responses => Event("""
            {"type":"response.completed","response":{"status":"completed","service_tier":"priority","usage":{"input_tokens":13,
             "output_tokens":5,"input_tokens_details":{"cached_tokens":3}}}}
            """),
        _ => Event("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}""") +
            Event("""{"type":"message_stop"}""")
    };

    private static ServiceTierUsage Expected(ProviderKind kind, bool unknown = false) => kind switch
    {
        ProviderKind.Anthropic => new("fast", "fast", unknown),
        ProviderKind.ChatCompletions => new("ultrafast", "default", unknown),
        _ => new("ultrafast", "priority", unknown)
    };

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    public async Task TierBillingUsesServedMetadataAndExactlyOneFinalSnapshotForJsonAndStreams(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var provider = new HttpChatProvider(client, Paid(kind));
        fixture.AddJson(Metered(kind));
        fixture.AddStream(StreamStart(kind) + StreamFinish(kind));
        fixture.AddStream(StreamStart(kind) + StreamFinish(kind));
        var events = new List<TokenUsage>();
        await provider.CompleteAsync(Prompt, [], _ => { }, events.Add, Token);
        await provider.CompleteAsync(Prompt, Tools, _ => { }, events.Add, Token);
        await provider.CompleteAccountedAsync(Prompt, _ => { }, events.Add, Token);
        Assert.Equal(3, fixture.Requests.Count);
        Assert.Equal(3, events.Count);
        Assert.All(events, usage => Assert.Equal(new TokenUsage(13, 5, 3) { Tier = Expected(kind) }, usage));
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    public async Task TierBillingRetainsOnlyConfirmedPartialCountersOnInterruption(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var provider = new HttpChatProvider(client, Paid(kind));
        foreach (var ending in new[] { "", Event("{"), Event("""{"error":{"message":"do not echo"}}""") })
        {
            fixture.AddStream(StreamStart(kind) + ending);
            var events = new List<TokenUsage>();
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.CompleteAsync(Prompt, [], _ => { }, events.Add, Token));
            Assert.DoesNotContain("do not echo", error.Message);
            Assert.Equal(new TokenUsage(13, 2, 3) { Tier = Expected(kind, true) }, Assert.Single(events));
        }
        Assert.Equal(3, fixture.Requests.Count);
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    public async Task TierBillingSurvivesCancellationDuringStreamingAndObserverFailure(ProviderKind kind)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var provider = new HttpChatProvider(client, Paid(kind));
        var events = new List<TokenUsage>();
        fixture.AddStream(StreamStart(kind));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.CompleteAsync(Prompt, [],
            _ => cancelled.Cancel(), events.Add, cancelled.Token));
        Assert.Equal(new TokenUsage(13, 2, 3) { Tier = Expected(kind, true) }, Assert.Single(events));
        fixture.AddJson(Metered(kind));
        events.Clear();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.CompleteAsync(Prompt, [], _ => throw new InvalidOperationException("display failure"), usage =>
            {
                events.Add(usage);
                throw new IOException("observer failure");
            }, Token));
        Assert.Equal("display failure", error.Message);
        Assert.Equal(new TokenUsage(13, 5, 3) { Tier = Expected(kind) }, Assert.Single(events));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("null", null)]
    [InlineData("\"DEFAULT\"", "default")]
    [InlineData("\" standard \"", "standard")]
    [InlineData("\"flex\"", "flex")]
    [InlineData("\"auto\"", "auto")]
    [InlineData("\"scale\"", "scale")]
    [InlineData("\"batch\"", "batch")]
    [InlineData("\"ultrafast\"", "ultrafast")]
    [InlineData("\"priority\"", "priority")]
    [InlineData("\"\"", "unknown")]
    [InlineData("\"untrusted model string\"", "unknown")]
    [InlineData("123", "unknown")]
    [InlineData("{\"secret\":\"untrusted model string\"}", "unknown")]
    [InlineData("\"priority\",\"service_tier\":\"default\"", "unknown")]
    public async Task TierBillingAllowsOnlyRecognizedServiceMetadata(string raw, string? expected)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        fixture.AddJson(Reply(ProviderKind.ChatCompletions)[..^1] + """
            ,"usage":{"prompt_tokens":5,"completion_tokens":0},"service_tier":
            """ + raw + "}");
        var events = new List<TokenUsage>();
        await new HttpChatProvider(client, Paid(ProviderKind.ChatCompletions))
            .CompleteAsync(Prompt, [], _ => { }, events.Add, Token);
        Assert.Equal(new TokenUsage(5, 0) { Tier = new("ultrafast", expected) }, Assert.Single(events));
        Assert.DoesNotContain("untrusted", JsonSerializer.Serialize(events));
    }

    [Fact]
    public async Task TierBillingCannotBeForgedByAssistantContentAndConflictingChunksAreUnknown()
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var events = new List<TokenUsage>();
        fixture.AddJson("""
            {"choices":[{"message":{"content":"service_tier: default","service_tier":"default"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":6,"completion_tokens":2,"service_tier":"default","speed":"fast"}}
            """);
        fixture.AddStream(StreamStart(ProviderKind.ChatCompletions) +
            Event("""{"service_tier":"ultrafast","choices":[]}""") + StreamFinish(ProviderKind.ChatCompletions));
        var provider = new HttpChatProvider(client, Paid(ProviderKind.ChatCompletions));
        await provider.CompleteAsync(Prompt, [], _ => { }, events.Add, Token);
        await provider.CompleteAsync(Prompt, [], _ => { }, events.Add, Token);
        Assert.Equal(new ServiceTierUsage("ultrafast", null), events[0].Tier);
        Assert.Equal(new ServiceTierUsage("ultrafast", "unknown"), events[1].Tier);
    }

    [Theory]
    [InlineData("{}", 0)]
    [InlineData("""{"prompt_tokens":6}""", 6)]
    [InlineData("""{"prompt_tokens":"bad","completion_tokens":1}""", 0)]
    [InlineData("""{"prompt_tokens":-1,"completion_tokens":1}""", 0)]
    [InlineData("""{"prompt_tokens":9223372036854775807,"completion_tokens":1}""", 0)]
    public async Task TierBillingMissingOrMalformedCountersAreNeverPricedAsZero(string counts, long input)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        var provider = new HttpChatProvider(client, Paid(ProviderKind.ChatCompletions));
        fixture.AddJson(Reply(ProviderKind.ChatCompletions)[..^1] + ",\"usage\":" + counts + "}");
        var events = new List<TokenUsage>();
        await provider.CompleteAsync(Prompt, [], _ => { }, events.Add, Token);
        Assert.Equal(new TokenUsage(input, 0) { Tier = new("ultrafast", null, true) }, Assert.Single(events));
    }
}
