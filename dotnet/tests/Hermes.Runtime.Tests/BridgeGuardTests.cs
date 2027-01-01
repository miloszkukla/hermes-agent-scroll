using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime.Tests;

public sealed class BridgeGuardTests
{
    private sealed class Scenario(params ToolCall[][] batches) : IChatProvider
    {
        private int _round;
        public List<ToolCall> Executed { get; } = [];
        public List<ChatMessage> Stored { get; } = [];
        public ChatMessage[] Receipts => Stored.Where(m => m.Role == "tool").ToArray();

        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_round == batches.Length ? new ChatMessage("assistant", "Done") :
                new ChatMessage("assistant", "", batches[_round++]));

        internal Task<ChatMessage> RunAsync(string[] allowed, Func<ToolCall, ToolResult>? result = null) =>
            new AgentLoop(this).RunAsync([new("user", "Inspect")],
                allowed.Select(name => new ToolDefinition(name, "Fixture", "{}")).ToArray(),
                (call, _) =>
                {
                    Executed.Add(call);
                    return Task.FromResult(result?.Invoke(call) ?? new ToolResult("same"));
                }, row => { Stored.Add(row); return Task.CompletedTask; }, _ => { },
                cancellationToken: TestContext.Current.CancellationToken);
    }

    private static ToolCall Bridge(string id, string name, string args = "{}", bool legacy = false) =>
        new(id, "tool_call", legacy
            ? JsonSerializer.Serialize(new { name, arguments = args })
            : JsonSerializer.Serialize(new { calls = new[] { new { name, arguments = JsonElement.Parse(args) } } }));

    [Theory]
    [InlineData("mcp__office__find", true)]
    [InlineData("mcp__office__find", false)]
    [InlineData("kanban_show", true)]
    [InlineData("kanban_create", false)]
    public async Task EquivalentDirectAndBridgedCallsRunOnceWithTheOriginalReceipt(string target, bool directFirst)
    {
        const string args = """{"item":"x","nested":{"b":2,"a":1}}""";
        var direct = new ToolCall("direct", target, """{ "nested":{"a":1,"b":2}, "item":"x" }""");
        var wrapped = Bridge("wrapped", target, args);
        var first = directFirst ? direct : wrapped;
        var scenario = new Scenario([first, directFirst ? wrapped : direct, Bridge("legacy", target, args, true)]);
        await scenario.RunAsync(["tool_call", target]);

        Assert.Equal(first, Assert.Single(scenario.Executed));
        Assert.Equal(first, Assert.Single(scenario.Stored[0].ToolCalls!));
        var receipt = Assert.Single(scenario.Receipts);
        Assert.Equal(first.Id, receipt.ToolCallId);
        Assert.Equal(first.Name, receipt.ToolName);
        Assert.False(receipt.IsError);
    }

    [Fact]
    public async Task DistinctBridgeTargetsWithIdenticalArgumentsRemainIndependent()
    {
        var scenario = new Scenario([
            Bridge("a", "mcp__mail__search"), Bridge("b", "mcp__docs__search"),
            Bridge("c", "kanban_list"), Bridge("d", "kanban_show"), Bridge("e", "kanban_list", """{"limit":2}""")
        ]);
        await scenario.RunAsync(["tool_call"]);
        Assert.Equal(["a", "b", "c", "d", "e"], scenario.Executed.Select(c => c.Id));
        Assert.All(scenario.Receipts, item => Assert.Equal("tool_call", item.ToolName));
    }

    [Theory]
    [InlineData("kanban_create")]
    [InlineData("mcp__notes__write")]
    public async Task ADisabledDirectToolCannotOverrideOrSuppressTheAllowedBridge(string target)
    {
        var bridge = Bridge("wrapper", target);
        var scenario = new Scenario([new("disabled", target, "{}"), bridge]);
        await scenario.RunAsync(["tool_call"]);
        Assert.Equal(bridge, Assert.Single(scenario.Executed));
        Assert.True(scenario.Receipts[0].IsError);
        Assert.Contains("disabled", scenario.Receipts[0].Content);
        Assert.Equal("wrapper", scenario.Receipts[1].ToolCallId);
        Assert.False(scenario.Receipts[1].IsError);

        var disabled = new Scenario([bridge]);
        await disabled.RunAsync([target]);
        Assert.Empty(disabled.Executed);
        Assert.True(Assert.Single(disabled.Receipts).IsError);
    }

    [Fact]
    public async Task RecursiveAmbiguousAndUndeferredTargetsCannotMasqueradeAsDirectCalls()
    {
        var direct = new ToolCall("direct", "kanban_list", "{}");
        var recursive = Bridge("recursive", "tool_call", Bridge("inner", "kanban_list").Arguments);
        var extra = new ToolCall("extra", "tool_call", """{"name":"kanban_list","arguments":{},"id":"bad"}""");
        var scenario = new Scenario([
            recursive, extra, direct, Bridge("hidden", "write_file"), new("write", "write_file", "{}"),
            Bridge("unknown", "kanban_unavailable"), new("other", "kanban_unavailable", "{}")
        ]);
        await scenario.RunAsync(["tool_call", "kanban_list", "write_file", "kanban_unavailable"],
            call => new ToolResult("unavailable", call.Name == "tool_call"));
        Assert.Equal(7, scenario.Executed.Count);
        Assert.Equal(recursive, scenario.Executed[0]);
        Assert.Equal(extra, scenario.Executed[1]);
        Assert.Equal(direct, scenario.Executed[2]);
        Assert.True(scenario.Receipts[0].IsError);
        Assert.False(scenario.Receipts[2].IsError);
    }

    [Fact]
    public async Task RepeatedMcpFailuresShareTheDirectCounterAndCannotResetByChangingTheEnvelope()
    {
        const string target = "mcp__docs__find";
        var sequence = Enumerable.Range(0, 6).Select(i => new[]
        {
            i % 3 == 0 ? new ToolCall(i.ToString(), target, """{"query":"term"}""") :
                Bridge(i.ToString(), target, """{"query":"term"}""", i % 3 == 2)
        }).ToArray();
        var scenario = new Scenario(sequence);
        await scenario.RunAsync([target, "tool_call"], _ => new ToolResult("failed", true));
        Assert.Equal(5, scenario.Executed.Count);
        var receipt = scenario.Receipts.Last();
        Assert.Equal("tool_call", receipt.ToolName);
        Assert.Contains("failed five times", receipt.Content);
    }

    [Theory]
    [InlineData("kanban_list")]
    [InlineData("kanban_show")]
    public async Task UnchangedBoardReadsShareTheLimitAcrossDirectAndBridgeRoutes(string target)
    {
        var scenario = new Scenario(Enumerable.Range(0, 6).Select(i => new[]
        {
            i % 2 == 0 ? new ToolCall(i.ToString(), target, "{}") : Bridge(i.ToString(), target)
        }).ToArray());
        await scenario.RunAsync(["tool_call", target]);
        Assert.Equal(5, scenario.Executed.Count);
        Assert.Contains("same result five times", scenario.Receipts.Last().Content);
    }

    [Theory]
    [InlineData("kanban_assign")]
    [InlineData("kanban_block")]
    [InlineData("kanban_comment")]
    [InlineData("kanban_complete")]
    [InlineData("kanban_create")]
    [InlineData("kanban_link")]
    [InlineData("kanban_request_changes")]
    [InlineData("kanban_request_review")]
    [InlineData("kanban_transition")]
    [InlineData("kanban_unblock")]
    [InlineData("kanban_unlink")]
    public async Task OnlySuccessfulBoardWritesResetEarlierReadLimits(string target)
    {
        foreach (bool direct in new[] { true, false })
        foreach (bool failed in new[] { true, false })
        {
            var reads = Enumerable.Range(0, 5).Select(i => new[] { Bridge(i.ToString(), "kanban_list") });
            var edit = direct ? new ToolCall("edit", target, "{}") : Bridge("edit", target);
            var scenario = new Scenario([.. reads, [edit], [Bridge("last", "kanban_list")]]);
            await scenario.RunAsync(["tool_call", target], call => new ToolResult("same", failed && call.Id == "edit"));
            Assert.Equal(failed ? 6 : 7, scenario.Executed.Count);
            Assert.Equal(failed, scenario.Receipts.Last().IsError);
        }
    }
}
