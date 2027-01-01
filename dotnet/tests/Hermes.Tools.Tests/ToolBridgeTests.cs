using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class ToolBridgeTests : ToolFixture
{
    private static readonly ToolDefinition Read = new("read_file", "Read a project file.",
        """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");
    private static readonly ToolDefinition Create = new("mcp__office__createIssue", "Create a new issue for a team.",
        """{"type":"object","properties":{"title":{"type":"string"},"priority":{"type":"integer"}},"required":["title"],"additionalProperties":false}""");
    private static readonly ToolDefinition List = new("mcp__office__listIssues", "List outstanding issues.",
        """{"type":"object","properties":{"assignee":{"type":"string"}}}""");
    private static readonly ToolDefinition Post = new("mcp__chat__postMessage", "Post a message to the selected channel.",
        """{"type":"object","properties":{"channel":{"type":"string"},"text":{"type":"string"}},"required":["text"]}""");
    private static readonly ToolDefinition Board = new("kanban_list", "List board tasks with approval.",
        """{"type":"object","properties":{"status":{"type":"string"}}}""");
    private static ToolBridge Bridge => new([Read, Create, List, Post, Board]);

    private static ToolCall Outer(string name, object args) => new("request", name, JsonSerializer.Serialize(args));
    private static Task<ToolResult> Unexpected(ToolCall _, CancellationToken __) =>
        throw new Xunit.Sdk.XunitException("This request should not be dispatched.");

    private static async Task<JsonElement> Ask(ToolBridge bridge, string name, object args)
    {
        var result = await bridge.ExecuteAsync(Outer(name, args), Unexpected, Token);
        Assert.False(result.IsError, result.Content);
        return JsonElement.Parse(result.Content);
    }

    [Fact]
    public void ANewBridgeUsesOnlyItsSuppliedTurnAndExactSelection()
    {
        var available = new List<ToolDefinition> { Read, Board, Create, new("tool_call", "fake", "{}") };
        var first = new ToolBridge(available, deferTools: [Create.Name, Board.Name, "missing"]);
        available.Clear();
        Assert.Equal(2, first.DeferredCount);
        Assert.Equal([Read, Board, Create], first.Available);
        Assert.Equal(["read_file", "tool_search", "tool_describe", "tool_call"], first.Definitions.Select(t => t.Name));
        Assert.DoesNotContain(first.Definitions, t => t.Description == "fake");
        Assert.All(first.Definitions, t => Assert.Equal("object", JsonElement.Parse(t.ParametersJson).GetProperty("type").GetString()));
        var second = new ToolBridge([Read, Board, Post], deferTools: [Create.Name]);
        Assert.Equal(0, second.DeferredCount);
        Assert.Equal([Read, Board, Post], second.Definitions);
        Assert.Equal([Read, Board, Post], new ToolBridge([Read, Board, Post], deferTools: []).Definitions);
        Assert.Empty(new ToolBridge([]).Definitions);
        Assert.Throws<ArgumentException>(() => new ToolBridge([Read, Read]));
        Assert.Throws<ArgumentException>(() => new ToolBridge([Read with { Name = "bad name" }]));
        Assert.Throws<ArgumentException>(() => new ToolBridge(Enumerable.Range(0, 257).Select(i => Create with { Name = $"fixture_{i}" })));
    }

    [Fact]
    public void CuratedDefaultsAndListingBudgetDoNotChangeUnderlyingAvailability()
    {
        var tools = new[] { Read, Post, Board, new ToolDefinition("session_search", "Inspect old conversations.", "{}") };
        var normal = new ToolBridge(tools);
        var bare = new ToolBridge(tools, contextLength: 10);
        Assert.Equal(2, normal.DeferredCount);
        Assert.Equal(tools, normal.Available);
        Assert.Equal(tools, bare.Available);
        Assert.Equal(normal.Definitions.Select(t => t.Name), bare.Definitions.Select(t => t.Name));
        Assert.Contains("Inspect old conversations", normal.Definitions.Single(d => d.Name == "tool_search").Description);
        Assert.DoesNotContain("session_search", bare.Definitions.Single(d => d.Name == "tool_search").Description);
        Assert.DoesNotContain("postMessage", bare.Definitions.Single(d => d.Name == "tool_search").Description);
        Assert.Contains(normal.Definitions, t => t.Name == "kanban_list");
    }

    [Fact]
    public async Task ListingKeepsThePurposeOnOneLineWhileDescriptionRetainsTheMcpPermissionNotice()
    {
        var tool = Post with { Description = "External MCP tool on chat. Requires permission. Post a message\n  to a channel." };
        var bridge = new ToolBridge([tool]);
        var listing = bridge.Definitions.Single(d => d.Name == "tool_search").Description;
        Assert.Contains("Normal approvals still apply.", listing);
        Assert.EndsWith("- mcp__chat__postMessage: Post a message to a channel.", listing);
        var description = await Ask(bridge, "tool_describe", new { names = tool.Name });
        Assert.Equal(tool.Description, description.GetProperty("tools").GetProperty(tool.Name).GetProperty("description").GetString());
    }

    [Fact]
    public async Task NaturalLanguageCanPointToLoadedNamesWithoutSharingTheirDescriptionOrSchema()
    {
        var result = await Ask(Bridge, "tool_search", new { queries = new[] { "please get my project files", "read   file", "office read file" } });
        var groups = result.GetProperty("results");
        Assert.Equal("read_file", groups[0].GetProperty("loaded")[0].GetString());
        Assert.Equal("read_file", groups[1].GetProperty("loaded")[0].GetString());
        Assert.False(groups[2].TryGetProperty("loaded", out _));
        Assert.DoesNotContain(Read.Description, result.GetRawText());
        Assert.False(result.GetProperty("tools").TryGetProperty("read_file", out _));
    }

    [Fact]
    public async Task QueriesShareDescriptionsWhilePreservingOrderAndDirectToolHints()
    {
        var result = await Ask(Bridge, "tool_search", new
        {
            queries = new[] { "office creating issues", "send messages", "createIssue", "read file", "unrelated vocabulary" }, limit = 1
        });
        Assert.Equal(3, result.GetProperty("total_available").GetInt32());
        var groups = result.GetProperty("results");
        Assert.Equal(5, groups.GetArrayLength());
        Assert.Equal(Create.Name, groups[0].GetProperty("matches")[0].GetString());
        Assert.Equal(Post.Name, groups[1].GetProperty("matches")[0].GetString());
        Assert.Equal(Create.Name, groups[2].GetProperty("matches")[0].GetString());
        Assert.Equal("loaded", groups[3].GetProperty("outcome").GetString());
        Assert.Equal("read_file", groups[3].GetProperty("loaded")[0].GetString());
        Assert.Equal("none", groups[4].GetProperty("outcome").GetString());
        Assert.Empty(groups[4].GetProperty("matches").EnumerateArray());
        var sources = groups[4].GetProperty("available_sources").EnumerateArray().ToArray();
        Assert.Equal(["chat", "office"], sources.Select(s => s.GetProperty("name").GetString()));
        var map = result.GetProperty("tools");
        Assert.Equal(2, map.GetPropertyCount());
        Assert.Equal("mcp-office", map.GetProperty(Create.Name).GetProperty("source_name").GetString());
        Assert.Equal("title", map.GetProperty(Create.Name).GetProperty("required")[0].GetString());
        Assert.False(map.GetProperty(Create.Name).TryGetProperty("parameters", out _));
    }

    [Fact]
    public async Task SearchUsesOnlyNamesDescriptionsAndParameterNamesFromThisTurn()
    {
        var first = new ToolBridge([List]);
        var second = new ToolBridge([Create]);
        var hit = await Ask(first, "tool_search", new { queries = "assignee" });
        Assert.Equal(List.Name, hit.GetProperty("results")[0].GetProperty("matches")[0].GetString());
        var miss = await Ask(second, "tool_search", new { queries = "assignee" });
        Assert.Empty(miss.GetProperty("tools").EnumerateObject());
        Assert.DoesNotContain(List.Name, miss.GetRawText());
        var directOnly = new ToolBridge([Read]);
        Assert.True((await directOnly.ExecuteAsync(Outer("tool_search", new { queries = "read" }), Unexpected, Token)).IsError);
    }

    [Fact]
    public async Task SearchCapsPerQueryAndStopsRepeatedMissesUntilTheNextTurn()
    {
        var catalog = Enumerable.Range(0, 40).Select(i => List with { Name = $"mcp__office__listIssues{i:D2}" }).ToArray();
        foreach (var limit in new[] { 1, 5, 25 })
        {
            var result = await Ask(new ToolBridge(catalog), "tool_search", new { queries = "list issues", limit });
            Assert.Equal(limit, result.GetProperty("results")[0].GetProperty("matches").GetArrayLength());
        }
        var fresh = new ToolBridge(catalog);
        var defaultResult = await Ask(fresh, "tool_search", new { queries = "list issues" });
        Assert.Equal(5, defaultResult.GetProperty("results")[0].GetProperty("matches").GetArrayLength());
        var search = new ToolBridge(catalog);
        var empty = await Ask(search, "tool_search", new { queries = Enumerable.Repeat("unknown tool name", 6) });
        Assert.True(empty.GetProperty("results")[2].TryGetProperty("notice", out _));
        var stopped = await Ask(search, "tool_search", new { queries = "list issues" });
        Assert.True(stopped.GetProperty("results")[0].GetProperty("refused").GetBoolean());
        var next = await Ask(new ToolBridge(catalog), "tool_search", new { queries = "list issues" });
        Assert.Equal("found", next.GetProperty("results")[0].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task DescribeDeduplicatesAndReportsAbsentOrDirectNamesWithoutTheirSchemas()
    {
        var result = await Ask(Bridge, "tool_describe", new { names = new[] { Create.Name, Post.Name, Create.Name, Read.Name, "absent" } });
        var tools = result.GetProperty("tools");
        Assert.Equal(2, tools.GetPropertyCount());
        var item = tools.GetProperty(Create.Name);
        Assert.Equal(Create.Description, item.GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(Create.ParametersJson), item.GetProperty("parameters")));
        Assert.Equal("absent", result.GetProperty("not_found")[0].GetString());
        Assert.Contains("directly", result.GetProperty("errors").GetProperty(Read.Name).GetString());
        Assert.DoesNotContain(Read.Description, result.GetRawText());
        var single = await Ask(Bridge, "tool_describe", new { names = List.Name });
        Assert.True(single.GetProperty("tools").TryGetProperty(List.Name, out _));
        Assert.False(single.TryGetProperty("not_found", out _));
    }

    [Fact]
    public async Task ACallCannotElevateDisabledDirectOrMissingToolsOrBatchLocalChanges()
    {
        var requests = new object[]
        {
            new { name = Read.Name, arguments = new { path = "source.md" } },
            new { name = Board.Name, arguments = new { } },
            new { name = "missing", arguments = new { } },
            new { name = "tool_search", arguments = new { queries = "issue" } },
            new { name = "tool_call", arguments = new { name = Create.Name } },
            new { name = Create.Name.ToUpperInvariant(), arguments = new { title = "example" } },
            new { calls = new[] { new { name = List.Name }, new { name = List.Name } } }
        };
        foreach (var request in requests)
        {
            var result = await Bridge.ExecuteAsync(Outer("tool_call", request), Unexpected, Token);
            Assert.True(result.IsError);
        }
        var absent = new ToolBridge([Read, Post], deferTools: [List.Name]);
        Assert.True((await absent.ExecuteAsync(Outer("tool_call", new { name = Post.Name }), Unexpected, Token)).IsError);
    }

    [Fact]
    public async Task UnderlyingDispatcherReceivesOneExactCallAndOwnsApprovalAndResult()
    {
        var request = Outer("tool_call", new { calls = new[] { new { name = Create.Name, arguments = new { title = "safe synthetic issue" } } } });
        var expected = new ToolResult("approved fixture", Attachments: [new("example", "text/plain", "c2FmZQ==")]);
        int calls = 0;
        var actual = await Bridge.ExecuteAsync(request, (inner, token) =>
        {
            calls++;
            Assert.Equal(Token, token);
            Assert.Equal(request.Id, inner.Id);
            Assert.Equal(Create.Name, inner.Name);
            Assert.Equal("safe synthetic issue", JsonElement.Parse(inner.Arguments).GetProperty("title").GetString());
            return Task.FromResult(expected);
        }, Token);
        Assert.Same(expected, actual);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkspaceIntegrationKeepsTheOriginalApprovalAndUndoPath(bool allow)
    {
        var approvals = new List<ApprovalRequest>();
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(allow);
        });
        var bridge = new ToolBridge(tools.Definitions, deferTools: ["write_file"]);
        var call = Outer("tool_call", new { name = "write_file", arguments = new { path = "note.md", content = "fixture" } });
        var result = await bridge.ExecuteAsync(call, tools.ExecuteAsync, Token);
        Assert.Equal(!allow, result.IsError);
        Assert.Equal(allow, File.Exists(Path.Join(Workspace, "note.md")));
        Assert.Equal(allow ? 1 : 0, tools.Checkpoints.Count);
        Assert.Equal("write_file", Assert.Single(approvals).ToolName);
        if (allow)
        {
            Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
            Assert.False(File.Exists(Path.Join(Workspace, "note.md")));
        }
    }

    [Fact]
    public async Task CancellationPreventsDispatchAndInterruptsAnActiveCall()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var request = Outer("tool_call", new { name = List.Name });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Bridge.ExecuteAsync(request, async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new ToolResult("never reached");
        }, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Bridge.ExecuteAsync(request, Unexpected, stop.Token));
    }
}
