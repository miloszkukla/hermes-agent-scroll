using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class UsagePrecedenceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const ProviderKind Chat = ProviderKind.ChatCompletions;
    private static readonly object Snapshot = new
    {
        prompt_tokens = 1234,
        completion_tokens = 56,
        prompt_tokens_details = new { cached_tokens = 1000 }
    };
    private static readonly TokenUsage Expected = new(1234, 56, 1000);

    private static string Events(params object[] frames) =>
        string.Concat(frames.Select(frame => "data: " + JsonSerializer.Serialize(frame) + "\n\n"));

    private static async Task<List<TokenUsage>> Observe(string content, bool stream = true, ProviderKind kind = Chat)
    {
        using var wire = new ProviderFixture();
        if (stream) wire.AddStream(content);
        else wire.AddJson(content);
        var reports = new List<TokenUsage>();
        var reply = await wire.Provider(kind).CompleteAsync(Prompt, [], _ => { }, reports.Add, Token);
        Assert.Equal("Hi", reply.Content);
        return reports;
    }

    [Theory]
    [InlineData(true, "null")]
    [InlineData(false, "null")]
    [InlineData(true, "{}")]
    [InlineData(false, "{}")]
    [InlineData(true, """{"total_tokens":1290}""")]
    [InlineData(false, """{"prompt_tokens":-1,"completion_tokens":999}""")]
    [InlineData(true, """{"input_tokens":"not a number","output_tokens":99}""")]
    public async Task ValidChoiceCountsSurviveAnAbsentEmptyOrMalformedTopLevelSnapshot(bool streaming, string outer)
    {
        var visible = new { content = "Hi" };
        var frame = new
        {
            choices = new[] { new { index = 0, delta = visible, message = visible, usage = Snapshot, finish_reason = "stop" } },
            usage = JsonSerializer.Deserialize<JsonElement>(outer)
        };
        var result = await Observe(streaming ? Events(frame) : JsonSerializer.Serialize(frame), streaming);
        Assert.Equal(Expected, Assert.Single(result));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 1)]
    public async Task ARealOuterSnapshotWinsInFullIncludingExplicitZeros(int input, int output)
    {
        var result = await Observe(Events(new
        {
            choices = new[] { new { delta = new { content = "Hi" }, usage = Snapshot, finish_reason = "stop" } },
            usage = new { prompt_tokens = input, completion_tokens = output }
        }));
        Assert.Equal(new TokenUsage(input, output), Assert.Single(result));
    }

    [Theory]
    [InlineData("{}", 1234, 56, 1000)]
    [InlineData("""{"completion_tokens":1.5}""", 1234, 56, 1000)]
    [InlineData("""{"prompt_tokens":9,"completion_tokens":2}""", 9, 2, 0)]
    [InlineData("""{"input_tokens":3}""", 3, 0, 0)]
    public async Task AUsageOnlyTrailerReplacesThePreviousSnapshotOnlyWhenCounted(string trailer, int input, int output, int cached)
    {
        var result = await Observe(Events(
            new { choices = new[] { new { delta = new { content = "Hi" }, usage = Snapshot } } },
            new { choices = new[] { new { delta = new { }, finish_reason = "stop", usage = new { } } }, usage = new { } },
            new { choices = Array.Empty<object>(), usage = JsonSerializer.Deserialize<JsonElement>(trailer) }));
        Assert.Equal(new TokenUsage(input, output, cached), Assert.Single(result));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"input_tokens":-1,"completion_tokens":2}""")]
    [InlineData("""{"input_tokens":false}""")]
    [InlineData("""{"cached_tokens":30}""")]
    [InlineData("""{"prompt_tokens":9223372036854775807,"completion_tokens":9}""")]
    public async Task EmptyOrMalformedUsageCannotInventAZeroCostRequest(string usage)
    {
        var frame = new
        {
            usage = JsonSerializer.Deserialize<JsonElement>(usage),
            choices = new object[]
            {
                new { index = 1, delta = new { content = "ignore" }, usage = Snapshot },
                new { index = 0, delta = new { content = "Hi" }, finish_reason = "stop" }
            }
        };
        Assert.Empty(await Observe(Events(frame)));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":20,"completion_tokens":5,"prompt_cache_hit_tokens":12}""", 20, 12)]
    [InlineData("""{"input_tokens":20,"output_tokens":5,"cached_tokens":7}""", 20, 7)]
    [InlineData("""{"prompt_tokens":20,"completion_tokens":5,"cache_read_input_tokens":9}""", 20, 9)]
    [InlineData("""{"prompt_tokens":20,"completion_tokens":5,"prompt_tokens_details":{"cached_tokens":9},"cached_tokens":15}""", 20, 9)]
    [InlineData("""{"prompt_tokens":20,"completion_tokens":5,"prompt_tokens_details":{"cached_tokens":0},"cached_tokens":15}""", 20, 15)]
    [InlineData("""{"prompt_tokens":20,"completion_tokens":5,"cached_tokens":7,"total_tokens":32}""", 27, 7)]
    [InlineData("""{"prompt_tokens":20,"completion_tokens":5,"cached_tokens":7,"total_tokens":32,"completion_tokens_details":{"reasoning_tokens":7}}""", 20, 7)]
    [InlineData("""{"prompt_tokens":20,"completion_tokens":5,"cached_tokens":7,"total_tokens":35,"cache_creation_input_tokens":3}""", 30, 7)]
    public async Task ChatCacheAliasesAndSeparateTotalsAreCountedOnce(string usage, int input, int cached)
    {
        var result = await Observe(Events(new
        {
            choices = new[] { new { delta = new { content = "Hi" }, finish_reason = "stop" } },
            usage = JsonSerializer.Deserialize<JsonElement>(usage)
        }));
        Assert.Equal(new TokenUsage(input, 5, cached), Assert.Single(result));
    }

    [Theory]
    [InlineData("null", 1234, 56, 1000)]
    [InlineData("{}", 1234, 56, 1000)]
    [InlineData("""{"input_tokens":7,"output_tokens":1}""", 7, 1, 0)]
    [InlineData("""{"input_tokens":0,"output_tokens":0}""", 0, 0, 0)]
    [InlineData("""{"input_tokens":-1,"output_tokens":9}""", 1234, 56, 1000)]
    public async Task ResponsesPrefersValidNestedReportsWithoutMixingWithOuterCache(string nested, int input, int output, int cached)
    {
        var terminal = new
        {
            type = "response.completed",
            response = new { status = "completed", usage = JsonSerializer.Deserialize<JsonElement>(nested) },
            usage = new { input_tokens = 1234, output_tokens = 56, input_tokens_details = new { cached_tokens = 1000 } }
        };
        var result = await Observe(Events(new { type = "response.output_text.delta", delta = "Hi" }, terminal),
            kind: ProviderKind.Responses);
        Assert.Equal(new TokenUsage(input, output, cached), Assert.Single(result));
    }

    [Fact]
    public async Task MalformedLaterAnthropicCountersCannotOverflowAValidPartialReport()
    {
        var result = await Observe(Events(
            new { type = "message_start", message = new { usage = new { prompt_tokens = 7, cache_read_input_tokens = 3 } } },
            new { type = "content_block_delta", delta = new { type = "text_delta", text = "Hi" } },
            new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { completion_tokens = long.MaxValue } },
            new { type = "message_stop" }), kind: ProviderKind.Anthropic);
        Assert.Equal(new TokenUsage(10, 0, 3), Assert.Single(result));
    }

    [Fact]
    public async Task AnthropicReportsRemainIncrementalUnlikeChatSnapshots()
    {
        var result = await Observe(Events(
            new { type = "message_start", message = new { usage = new { input_tokens = 7, cache_read_input_tokens = 3, cache_creation_input_tokens = 2 } } },
            new { type = "content_block_delta", delta = new { type = "text_delta", text = "Hi" } },
            new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 4 } },
            new { type = "message_stop" }), kind: ProviderKind.Anthropic);
        Assert.Equal(new TokenUsage(12, 4, 3), Assert.Single(result));
    }
}
