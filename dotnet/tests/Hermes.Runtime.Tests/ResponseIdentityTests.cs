using System.Text;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class ResponseIdentityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string A = """{"name":"first"}""";
    private const string B = """{"name":"second"}""";

    private static object Item(string? id, string? call, string? args = "", string? status = null) =>
        new { type = "function_call", id, call_id = call, name = "read_file", arguments = args, status };

    private static object Added(string id, string? call, int? index = null) =>
        new { type = "response.output_item.added", output_index = index, item = Item(id, call, status: "in_progress") };

    private static object Delta(string? id, string args, int? index = null) =>
        new { type = "response.function_call_arguments.delta", item_id = id, output_index = index, delta = args };

    private static object Done(string? id, string? call, string? args, int? index = null, string? status = "completed") =>
        new { type = "response.output_item.done", output_index = index, item = Item(id, call, args, status) };

    private static object Completed(params object[] output) =>
        new { type = "response.completed", response = new { status = "completed", output } };

    private static string Events(params object[] frames) =>
        string.Concat(frames.Select(frame => "data: " + JsonSerializer.Serialize(frame) + "\n\n"));

    private static async Task<IReadOnlyList<ToolCall>> Decode(params object[] frames)
    {
        using var wire = new ProviderFixture();
        wire.AddStream(Events(frames));
        var reply = await wire.Provider(ProviderKind.Responses).CompleteAsync(Prompt, Tools, _ => { }, cancellationToken: Token);
        return reply.ToolCalls!;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, null)]
    [InlineData(null, 0)]
    [InlineData(1, 0)]
    public async Task ParallelCallsRemainDistinctAndReplayInProviderOrder(int? first, int? second)
    {
        using var wire = new ProviderFixture();
        wire.AddStream(Events(Added("one", "call_a", first), Added("two", "call_b", second),
            Delta("two", B), Delta("one", A), Done("alias", "call_a", " "), Completed()));
        wire.AddJson(Reply(ProviderKind.Responses));
        var ran = new List<ToolCall>();
        var rows = new List<ChatMessage>();
        await new AgentLoop(wire.Provider(ProviderKind.Responses)).RunAsync(Prompt, Tools,
            (call, _) => { ran.Add(call); return Task.FromResult(new ToolResult("Result for " + call.Id)); },
            row => { rows.Add(row); return Task.CompletedTask; }, _ => { }, cancellationToken: Token);

        ToolCall a = new("call_a", "read_file", A), b = new("call_b", "read_file", B);
        ToolCall[] expected = first > second ? [b, a] : [a, b];
        Assert.Equal(expected, ran);
        Assert.Equal(expected, rows[0].ToolCalls);
        var items = wire.Requests[1].Body.GetProperty("input").EnumerateArray().Where(
            item => item.TryGetProperty("call_id", out _)).ToArray();
        Assert.Equal(4, items.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            var id = expected[i].Id;
            Assert.Equal("function_call", items[i].GetProperty("type").GetString());
            Assert.Equal(id, items[i].GetProperty("call_id").GetString());
            Assert.Equal(expected[i].Arguments, items[i].GetProperty("arguments").GetString());
            Assert.Equal("function_call_output", items[i + 2].GetProperty("type").GetString());
            Assert.Equal(id, items[i + 2].GetProperty("call_id").GetString());
            Assert.Equal("Result for " + id, items[i + 2].GetProperty("output").GetString());
        }
    }

    [Fact]
    public async Task AliasesAndTerminalSnapshotsDoNotDuplicateOrReorderCalls()
    {
        var result = await Decode(Added("one", "a"), Added("two", "b"), Added("alias", "a"), Added("three", "c"),
            Delta("one", A), Done("two-done", "b", B), Done("one-done", "a", ""),
            Completed(Item("alias", "a", null), Item("two-final", "b", " ")));
        Assert.Equal([new ToolCall("a", "read_file", A), new("b", "read_file", B), new("c", "read_file", "{}")], result);
    }

    [Fact]
    public async Task StableCallIdWinsOverConflictingSecondaryIdentifiers()
    {
        var result = await Decode(Added("one", "a", 0), Added("two", "b", 1), Delta("two", B),
            Done("two", "a", A, 1), Completed());
        Assert.Equal([new ToolCall("a", "read_file", A), new("b", "read_file", B)], result);
    }

    [Fact]
    public async Task ANewCallIdCannotReplaceAPreviouslyIdentifiedCall()
    {
        var result = await Decode(Added("one", "a", 0), Delta("one", A), Done("one", "different", B, 0), Completed());
        Assert.Equal([new ToolCall("a", "read_file", A), new("different", "read_file", B)], result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BlankCallIdsUseItemIdThenIndex(string? blank)
    {
        var result = await Decode(Added("one", "a", 0), Added("two", "b", 1),
            Delta("rotated", B, 1), Done("one", blank, A, 1), Completed());
        Assert.Equal([new ToolCall("a", "read_file", A), new("b", "read_file", B)], result);
    }

    [Fact]
    public async Task ACallIdFirstSeenOnDoneCanMatchAnEarlierPosition()
    {
        var result = await Decode(Added("one", null, 2), Delta("one", A),
            new { type = "response.function_call_arguments.done", item_id = "one", arguments = " " },
            Done("rotated", "a", null, 2), Completed());
        Assert.Equal(new ToolCall("a", "read_file", A), Assert.Single(result));
    }

    [Fact]
    public async Task UnaddressedFragmentsCannotBeAssignedArbitrarily()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Decode(Added("one", "a"), Added("two", "b"), Delta(null, A), Completed()));
    }

    [Theory]
    [InlineData("in_progress")]
    [InlineData("incomplete")]
    [InlineData("failed")]
    public async Task OuterCompletionCannotResurrectAnUnfinishedItem(string status)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Decode(Done("one", "a", A, 0), Done("two", "b", B, 1, status), Completed()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Decode(Completed(Item("one", "a", A), Item("two", "b", B, status))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInitiallyUnaddressedDeltaBelongsToTheFirstIdentifiedMessage(bool announceDone)
    {
        var message = new
        {
            type = "message", id = "first", content = new[] { new { type = "output_text", text = "Hello!" } }
        };
        var first = new { type = "response.output_text.delta", delta = "Hello" };
        var done = new { type = "response.output_item.done", output_index = 0, item = message };
        using var wire = new ProviderFixture();
        wire.AddStream(announceDone ? Events(first, done, Completed(message)) : Events(first, Completed(message)));
        var text = new StringBuilder();
        var result = await wire.Provider(ProviderKind.Responses).CompleteAsync(Prompt, Tools, s => text.Append(s), cancellationToken: Token);
        Assert.Equal("Hello!", result.Content);
        Assert.Equal(result.Content, text.ToString());
    }

    [Fact]
    public async Task DistinctUnindexedMessagesPreserveEachVisiblePartOnlyOnce()
    {
        static object Message(string id, string text) => new
        {
            type = "message", id, content = new[] { new { type = "output_text", text } }
        };
        using var wire = new ProviderFixture();
        wire.AddStream(Events(
            new { type = "response.output_item.added", item = Message("one", "") },
            new { type = "response.output_text.delta", item_id = "one", delta = "first" },
            new { type = "response.output_item.done", item = Message("one", "first") },
            new { type = "response.output_item.done", item = Message("two", " part") },
            Completed(Message("one", "first"), Message("two", " part"))));
        var text = new StringBuilder();
        var result = await wire.Provider(ProviderKind.Responses).CompleteAsync(Prompt, Tools, s => text.Append(s), cancellationToken: Token);
        Assert.Equal("first part", result.Content);
        Assert.Equal(result.Content, text.ToString());
    }
}
