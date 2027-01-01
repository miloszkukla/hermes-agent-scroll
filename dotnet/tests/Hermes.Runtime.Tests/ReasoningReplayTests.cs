using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ReasoningReplayTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Anthropic = "https://api.anthropic.com/v1";
    private const string OpenAI = "https://api.openai.com/v1";

    private sealed class Turn
    {
        internal readonly List<ChatMessage> Rows = [];
        internal readonly List<ToolCall> Effects = [];
        internal readonly StringBuilder Display = new();

        internal Task<ChatMessage> Run(IChatProvider provider,
            Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>>? select = null,
            Func<ToolCall, CancellationToken, Task<ToolResult>>? execute = null, IReadOnlyList<ChatMessage>? history = null) =>
            new AgentLoop(provider).RunAsync(history ?? Prompt, Tools, (call, token) =>
            {
                Effects.Add(call);
                return execute?.Invoke(call, token) ?? Task.FromResult(new ToolResult("ok"));
            }, row => { Rows.Add(row); return Task.CompletedTask; }, fragment => Display.Append(fragment),
                selectContext: select, cancellationToken: Token,
                commit: row => Task.FromResult(row with { Sequence = 3 + Rows.Count, Timestamp = DateTimeOffset.UtcNow }));
    }

    private static string Response(string blob, string id = "tool-a") => JsonSerializer.Serialize(new
    {
        status = "completed",
        output = new object[]
        {
            new { type = "reasoning", id = "rs_private", encrypted_content = blob, summary = Array.Empty<object>() },
            new { type = "function_call", id = "fc_private", call_id = id, name = "read_file", arguments = "{}" }
        }
    });

    private static string Claude(string signature, string id = "tool-a") => JsonSerializer.Serialize(new
    {
        type = "message", stop_reason = "tool_use",
        content = new object[]
        {
            new { type = "thinking", thinking = "private thoughts", signature, cache_control = "omit" },
            new { type = "text", text = "Checking." },
            new { type = "redacted_thinking", data = "private seal", extra = "omit" },
            new { type = "tool_use", id, name = "read_file", input = new { name = id } }
        }
    });

    [Fact]
    public async Task SignedBlocksPreserveTheirOrderAcrossTheEntireActiveToolLoop()
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Claude("private sig one"));
        wire.AddJson(Claude("private sig two", "tool-b"));
        wire.AddJson(Reply(ProviderKind.Anthropic));
        var turn = new Turn();
        await turn.Run(wire.Provider(ProviderKind.Anthropic, Anthropic, "claude-sonnet-4-6", "high"));

        Assert.Equal(2, turn.Effects.Count);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
        Assert.Equal("Checking.Checking.All done", turn.Display.ToString());
        var messages = wire.Requests[2].Body.GetProperty("messages");
        Assert.Equal(5, messages.GetArrayLength());
        foreach (int i in new[] { 1, 3 })
        {
            var blocks = messages[i].GetProperty("content");
            Assert.Equal(["thinking", "text", "redacted_thinking", "tool_use"],
                blocks.EnumerateArray().Select(b => b.GetProperty("type").GetString()));
            Assert.Equal(i == 1 ? "private sig one" : "private sig two", blocks[0].GetProperty("signature").GetString());
            Assert.Equal("private thoughts", blocks[0].GetProperty("thinking").GetString());
            Assert.Equal("private seal", blocks[2].GetProperty("data").GetString());
            Assert.DoesNotContain("omit", blocks.GetRawText());
            Assert.Equal(blocks[3].GetProperty("id").GetString(),
                messages[i + 1].GetProperty("content")[0].GetProperty("tool_use_id").GetString());
        }
    }

    [Fact]
    public async Task SplitThinkingAndSignatureDeltasArePrivateAndReplayExactlyOnce()
    {
        using var wire = new ProviderFixture();
        wire.AddStream("""
            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"private "}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"λ"}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"first"}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"second"}}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"a","name":"read_file","input":{}}}

            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"}}

            data: {"type":"message_stop"}

            """ + "\n");
        wire.AddJson(Reply(ProviderKind.Anthropic));
        var turn = new Turn();
        await turn.Run(wire.Provider(ProviderKind.Anthropic, Anthropic));
        var blocks = wire.Requests[1].Body.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(2, blocks.GetArrayLength());
        Assert.Equal("private λ", blocks[0].GetProperty("thinking").GetString());
        Assert.Equal("firstsecond", blocks[0].GetProperty("signature").GetString());
        Assert.Equal("All done", turn.Display.ToString());
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
        Assert.DoesNotContain("firstsecond", JsonSerializer.Serialize(turn.Rows));
    }

    [Theory]
    [InlineData("https://api.deepseek.com/anthropic/v1", true)]
    [InlineData("https://api.kimi.com/coding/v1", true)]
    [InlineData("https://api.moonshot.ai/v1", true)]
    [InlineData("https://api.deepseek.com/v1", false)]
    [InlineData("https://api.anthropic.com.example.test/v1", false)]
    [InlineData(Anthropic, false)]
    public async Task UnsignedThinkingRequiresAnEligibleRoute(string endpoint, bool permitted)
    {
        using var wire = new ProviderFixture();
        wire.AddJson("""
            {"type":"message","stop_reason":"tool_use","content":[
               {"type":"thinking","thinking":"private reasoning"},
               {"type":"tool_use","id":"a","name":"read_file","input":{}}]}
            """);
        wire.AddJson(Reply(ProviderKind.Anthropic));
        var turn = new Turn();
        await turn.Run(wire.Provider(ProviderKind.Anthropic, endpoint));
        var blocks = wire.Requests[1].Body.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(permitted, blocks.GetRawText().Contains("private reasoning", StringComparison.Ordinal));
        Assert.DoesNotContain("signature", blocks.GetRawText());
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
    }

    [Theory]
    [InlineData("https://api.deepseek.com/anthropic/v1")]
    [InlineData("https://api.anthropic.com.attacker.test/v1")]
    [InlineData("https://api.anthropic.com:9443/v1")]
    public async Task IncompatibleRelaysDoNotReceiveSignedOrRedactedBlocks(string endpoint)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Claude("private signature"));
        wire.AddJson(Reply(ProviderKind.Anthropic));
        await new Turn().Run(wire.Provider(ProviderKind.Anthropic, endpoint));
        Assert.DoesNotContain("private", wire.Requests[1].Body.GetRawText());
    }

    [Fact]
    public async Task ResponsesUsesOnlyEncryptedStateAndSafePartsInAnnouncedOrder()
    {
        using var wire = new ProviderFixture();
        wire.AddStream("""
            data: {"type":"response.output_item.added","item":{"id":"rs_a","type":"reasoning","summary":[]}}

            data: {"type":"response.output_item.done","item":{"id":"rs_a","type":"reasoning","encrypted_content":"opaque-one","content":"omit","header":"omit","summary":[{"type":"summary_text","text":"private summary","omit":true}]}}

            data: {"type":"response.output_item.added","item":{"id":"m","type":"message","phase":"analysis"}}

            data: {"type":"response.output_text.delta","item_id":"m","delta":"omit hidden analysis"}

            data: {"type":"response.output_item.done","item":{"id":"m","type":"message","phase":"analysis","content":[{"type":"output_text","text":"omit hidden analysis"}]}}

            data: {"type":"response.output_item.done","item":{"id":"msg_a","type":"message","content":[{"type":"output_text","text":"Checking "},{"type":"output_text","text":"now."}]}}

            data: {"type":"response.output_item.done","item":{"id":"fc_a","type":"function_call","call_id":"call_a","name":"read_file","arguments":"{}"}}

            data: {"type":"response.output_item.done","item":{"id":"rs_b","type":"reasoning","encrypted_content":"opaque-two","summary":[]}}

            data: {"type":"response.output_item.added","item":{"id":"fc_b","type":"function_call","call_id":"call_b","name":"read_file","arguments":"{\"name\":\"two\"}"}}

            data: {"type":"response.completed","response":{"status":"completed","output":[]}}

            """ + "\n");
        wire.AddJson(Reply(ProviderKind.Responses));
        var turn = new Turn();
        await turn.Run(wire.Provider(ProviderKind.Responses, OpenAI, "gpt-5"));
        Assert.Equal("Checking now.All done", turn.Display.ToString());
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
        Assert.DoesNotContain("opaque", JsonSerializer.Serialize(turn.Rows));
        var body = wire.Requests[1].Body;
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.Equal("reasoning.encrypted_content", body.GetProperty("include")[0].GetString());
        var items = body.GetProperty("input").EnumerateArray().Skip(2).ToArray();
        Assert.Equal(["reasoning", "message", "function_call", "reasoning", "function_call",
            "function_call_output", "function_call_output"], items.Select(i => i.GetProperty("type").GetString()));
        Assert.All(items, item => Assert.False(item.TryGetProperty("id", out _)));
        Assert.Equal("opaque-one", items[0].GetProperty("encrypted_content").GetString());
        Assert.Equal("private summary", items[0].GetProperty("summary")[0].GetProperty("text").GetString());
        Assert.Equal(2, items[1].GetProperty("content").GetArrayLength());
        Assert.Equal("opaque-two", items[3].GetProperty("encrypted_content").GetString());
        Assert.DoesNotContain("omit", body.GetRawText());
    }
}
