using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ReasoningReplayTests
{
    private static object ToolDelta(object? id, string? name, string? arguments, int? index = 0) => new
    {
        tool_calls = new[] { new { index, id, function = new { name, arguments } } }
    };

    [Fact]
    public async Task ReusedToolIndexPreservesBothSignaturesAndBothReceipts()
    {
        using var wire = new ProviderFixture();
        wire.AddStream(ChatEvents(
            new { tool_calls = new[] { SignedTool("private-a", "call-a") } },
            new { tool_calls = new[] { SignedTool("private-b", "call-b") } },
            new { tool_calls = new[] { SignedTool("private-c", "call-c", 1) } }));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat, Gemini, "gemini-3"));
        Assert.Equal(["call-a", "call-b", "call-c"], turn.Effects.Select(e => e.Id));
        var messages = wire.Requests[1].Body.GetProperty("messages");
        var calls = Assistant(wire).GetProperty("tool_calls");
        for (int i = 0; i < turn.Effects.Count; i++)
        {
            var id = turn.Effects[i].Id;
            Assert.Equal(id, calls[i].GetProperty("id").GetString());
            Assert.Equal("private-" + id[^1], calls[i].GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
            Assert.Equal(id, messages[i + 3].GetProperty("tool_call_id").GetString());
            Assert.Equal(JsonSerializer.Serialize(new { name = id }), turn.Effects[i].Arguments);
        }
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RotatingIdsContinueIncompleteJsonAndOnlySplitAfterBalancedArguments(bool repeatName)
    {
        using var wire = new ProviderFixture();
        string? name = repeatName ? "read_file" : null;
        const string filename = "literal braces }{ inside \"a string\" and \\\\";
        var args = JsonSerializer.Serialize(new { name = filename });
        int split = args.IndexOf("}{", StringComparison.Ordinal) + 1;
        wire.AddStream(ChatEvents(
            ToolDelta(1, "read_file", args[..split]),
            ToolDelta("rotated", name, args[split..^2]),
            ToolDelta(2, name, args[^2..]),
            ToolDelta(3, "read_file", """{"name":"b"}""")));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat));
        Assert.Equal([new ToolCall("2", "read_file", args), new ToolCall("3", "read_file", """{"name":"b"}""")], turn.Effects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IntegerIdsAreStringsInHistoryAndWireReplay(bool streaming)
    {
        using var wire = new ProviderFixture();
        var delta = ToolDelta(0, "read_file", "{}");
        if (streaming) wire.AddStream(ChatEvents(delta));
        else wire.AddJson(ChatReply(delta));
        wire.AddJson(Reply(Chat));
        var turn = new Turn();
        await turn.Run(wire.Provider(Chat));
        Assert.Equal("0", Assert.Single(turn.Effects).Id);
        Assert.Equal("0", Assistant(wire).GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("0", wire.Requests[1].Body.GetProperty("messages")[3].GetProperty("tool_call_id").GetString());
    }

    [Fact]
    public async Task DifferentNamesAtTheSameIndexUseDifferentCallSlots()
    {
        using var wire = new ProviderFixture();
        wire.AddStream(ChatEvents(
            ToolDelta("a", "search", "{\"query\":"),
            ToolDelta(null, null, "\"x\"}"),
            ToolDelta("b", "read_file", "{}")));
        var reply = await wire.Provider(Chat).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token);
        Assert.Equal([new ToolCall("a", "search", """{"query":"x"}"""), new ToolCall("b", "read_file", "{}")], reply.ToolCalls);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("malformed")]
    [InlineData("retired")]
    [InlineData("missing-name")]
    [InlineData("wrong-index")]
    [InlineData("signed-fragment")]
    [InlineData("unknown-index")]
    [InlineData("fractional-id")]
    public async Task AmbiguousSiblingsCannotTriggerAnyToolOrSaveAnExecutableBatch(string fault)
    {
        using var wire = new ProviderFixture();
        var sibling = ToolDelta("b", "read_file", """{"name":"b"}""", 1);
        object[] deltas = fault switch
        {
            "truncated" => [ToolDelta("a", "read_file", "{"), ToolDelta("b", "other", "{}")],
            "malformed" => [ToolDelta("a", "read_file", """{"name":"a",}"""), ToolDelta("b", "read_file", "{}")],
            "retired" => [ToolDelta("a", "read_file", "{}"), ToolDelta("b", "read_file", "{}"), ToolDelta("a", "read_file", "{}")],
            "missing-name" => [ToolDelta("a", "read_file", "{}"), ToolDelta("b", null, "{}")],
            "wrong-index" => [sibling, ToolDelta("b", null, " ", 0)],
            "signed-fragment" => [ToolDelta("a", "read_file", ""), new { tool_calls = new[] { SignedTool("private-signature", "b") } }],
            "unknown-index" => [ToolDelta("a", "read_file", "{}"), sibling, ToolDelta(null, null, "}", null)],
            _ => [ToolDelta(1.25, "read_file", "{}")]
        };
        wire.AddStream(ChatEvents(deltas));
        var turn = new Turn();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => turn.Run(wire.Provider(Chat, Gemini)));
        Assert.DoesNotContain("private-signature", error.ToString());
        Assert.Empty(turn.Effects);
        Assert.Empty(turn.Rows);
        Assert.Single(wire.Requests);
    }
}
