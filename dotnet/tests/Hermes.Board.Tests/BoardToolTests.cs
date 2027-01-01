using System.Text.Json;
using Hermes.Core;

namespace Hermes.Board.Tests;

public sealed class BoardToolTests : BoardFixture
{
    private static readonly ApprovalHandler Allow = (_, _) => Task.FromResult(true);
    private static readonly ApprovalHandler Deny = (_, _) => Task.FromResult(false);

    private Task<ToolResult> Call(string name, object args, ApprovalHandler? approve) =>
        BoardTools.ExecuteAsync(Board, new("id", name, JsonSerializer.Serialize(args)), approve, Token);

    private async Task<JsonElement> Run(string name, object args)
    {
        var result = await Call(name, args, Allow);
        Assert.False(result.IsError, result.Content);
        return JsonSerializer.Deserialize<JsonElement>(result.Content);
    }

    [Fact]
    public void EveryDefinitionHasAUniqueNameAndRequiredProperties()
    {
        Assert.Equal(BoardTools.Definitions.Count, BoardTools.Definitions.DistinctBy(d => d.Name).Count());
        foreach (var definition in BoardTools.Definitions)
        {
            Assert.True(BoardTools.HasTool(definition.Name));
            var obj = JsonSerializer.Deserialize<JsonElement>(definition.ParametersJson);
            Assert.Equal("object", obj.GetProperty("type").GetString());
            foreach (var key in obj.GetProperty("required").EnumerateArray())
                Assert.True(obj.GetProperty("properties").TryGetProperty(key.GetString()!, out _));
        }
        Assert.False(BoardTools.HasTool("kanban_not_a_tool"));
    }

    [Fact]
    public async Task DeniedReadsAndWritesDoNotCreateABoardOrShareTasks()
    {
        Assert.True((await Call("kanban_create", new { title = "No approval" }, null)).IsError);
        Assert.True((await Call("kanban_create", new { title = "Decline" }, Deny)).IsError);
        Assert.True((await Call("kanban_list", new { }, Deny)).IsError);
        Assert.False(File.Exists(Board.DatabasePath));
        var task = Board.Create("Hidden task");
        var read = await Call("kanban_show", new { task_id = task.Id }, Deny);
        Assert.True(read.IsError);
        Assert.DoesNotContain("Hidden task", read.Content);
        Assert.True((await Call("kanban_comment", new { task_id = task.Id, body = "No approval" }, Deny)).IsError);
        Assert.Empty(Board.Details(task.Id).Comments);
    }

    [Theory]
    [InlineData("kanban_list", """{"limit":0}""")]
    [InlineData("kanban_list", """{"include_archived":"false"}""")]
    [InlineData("kanban_create", """{"title":"duplicate","title":"key"}""")]
    [InlineData("kanban_create", """{"title":"invalid","parents":[24]}""")]
    [InlineData("kanban_create", """{"title":"wrong","workspace_path":"/tmp"}""")]
    [InlineData("kanban_complete", """{"task_id":"abc"}""")]
    [InlineData("kanban_transition", """{"task_id":"abc","status":"done"}""")]
    [InlineData("kanban_unknown", "{}")]
    public async Task MalformedUnsupportedAndAmbiguousActionsDoNotReachReview(string tool, string json)
    {
        var result = await BoardTools.ExecuteAsync(Board, new("id", tool, json),
            (_, _) => throw new Xunit.Sdk.XunitException("Unexpected approval"), Token);
        Assert.True(result.IsError);
        Assert.False(File.Exists(Board.DatabasePath));
    }

    [Fact]
    public async Task ReviewCannotCommitAgainstAChangedBoard()
    {
        var task = Board.Create("Original");
        var result = await Call("kanban_assign", new { task_id = task.Id, assignee = "assistant" }, (request, _) =>
        {
            Assert.Equal("kanban_assign", request.ToolName);
            Assert.Contains(task.Id, request.Details);
            Assert.Contains("assistant", request.Details);
            new BoardStore(Home).Assign(task.Id, "other");
            return Task.FromResult(true);
        });
        Assert.True(result.IsError);
        Assert.Contains("changed during approval", result.Content);
        Assert.Equal("other", Board.Get(task.Id).Assignee);
    }

    [Fact]
    public async Task CancellationAfterApprovalPreventsWrites()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var call = new ToolCall("id", "kanban_create", """{"title":"cancelled"}""");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BoardTools.ExecuteAsync(Board, call, (_, _) =>
        {
            cts.Cancel();
            return Task.FromResult(true);
        }, cts.Token));
        Assert.False(File.Exists(Board.DatabasePath));
    }

    [Fact]
    public async Task EndToEndToolsGateChildrenAndShareRedactedHandoffsAndComments()
    {
        var parent = await Run("kanban_create", new { title = "Research", body = "password=example-value", assignee = "researcher" });
        var id = parent.GetProperty("task_id").GetString()!;
        var child = await Run("kanban_create", new { title = "Document", parents = new[] { id } });
        var dependent = child.GetProperty("task_id").GetString()!;
        Assert.True(child.GetProperty("gated").GetBoolean());
        var list = await Run("kanban_list", new { assignee = "researcher" });
        Assert.Equal(1, list.GetProperty("count").GetInt32());
        var first = await Run("kanban_list", new { limit = 1 });
        Assert.True(first.GetProperty("truncated").GetBoolean());
        var second = await Run("kanban_list", new { limit = 1, offset = first.GetProperty("next_offset").GetInt32() });
        Assert.False(second.GetProperty("truncated").GetBoolean());
        Assert.Equal(id, second.GetProperty("tasks")[0].GetProperty("parents")[0].GetString());
        Assert.Equal(1, first.GetProperty("tasks")[0].GetProperty("child_count").GetInt32());
        await Run("kanban_comment", new { task_id = id, body = "password=comment-value" });
        var detail = await Run("kanban_show", new { task_id = id });
        Assert.Equal("assistant", Assert.Single(detail.GetProperty("comments").EnumerateArray()).GetProperty("author").GetString());
        Assert.DoesNotContain("example-value", detail.GetRawText());
        Assert.DoesNotContain("comment-value", detail.GetRawText());
        await Run("kanban_transition", new { task_id = id, status = "running" });
        await Run("kanban_request_review", new { task_id = id, summary = "Initial findings", reviewer = "editor" });
        await Run("kanban_request_changes", new { task_id = id, reason = "More evidence" });
        await Run("kanban_block", new { task_id = id, reason = "Missing data", kind = "needs_input" });
        await Run("kanban_unblock", new { task_id = id });
        await Run("kanban_complete", new { task_id = id, summary = "Recovered data" });
        var ready = await Run("kanban_show", new { task_id = dependent });
        Assert.Equal("ready", ready.GetProperty("task").GetProperty("status").GetString());
        Assert.Empty(ready.GetProperty("unsatisfied_parents").EnumerateArray());
        Assert.Equal("Recovered data", Assert.Single(ready.GetProperty("parent_handoffs").EnumerateArray()).GetProperty("result").GetString());
        await Run("kanban_unlink", new { parent_id = id, child_id = dependent });
        Assert.Empty(Board.Details(dependent).Parents);
        await Run("kanban_link", new { parent_id = id, child_id = dependent });
        await Run("kanban_assign", new { task_id = dependent, assignee = "writer" });
        Assert.Equal("writer", Board.Get(dependent).Assignee);
    }
}
