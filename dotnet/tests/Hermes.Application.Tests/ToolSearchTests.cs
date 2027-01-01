using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolSearchResolvesOnlyGrantedActionsAndShowsTheRealApproval(bool allow)
    {
        _host.Configure(_host.Settings with { ToolSearch = true });
        var session = _host.CreateChat();
        var report = _host.ContextBreakdown(session.Id, Token);
        Assert.Contains(report.Toolsets, row => row.Id == "tool_search");
        Assert.DoesNotContain(report.Toolsets, row => row.Id == "board");
        var approvals = new List<ApprovalRequest>();
        _provider.Respond = (messages, _) =>
        {
            ToolCall? next = messages[^1].ToolName switch
            {
                null => new("find", "tool_search", """{"queries":["kanban_create"]}"""),
                "tool_search" => new("describe", "tool_describe", """{"names":["kanban_create"]}"""),
                "tool_describe" => new("change", "tool_call",
                    """{"calls":[{"name":"kanban_create","arguments":{"title":"Double check the release"}}]}"""),
                _ => null
            };
            return Task.FromResult(next == null ? new ChatMessage("assistant", "Done") : new ChatMessage("assistant", "", [next]));
        };
        await _host.SendAsync(session.Id, "Plan", new(Approve: (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(allow);
        }), cancellationToken: Token);

        var review = Assert.Single(approvals);
        Assert.Equal("kanban_create", review.ToolName);
        Assert.Contains("Double check the release", review.Details);
        Assert.Equal(allow ? 1 : 0, _host.Board.List().Count);
        var results = _host.Store.Messages(session.Id).Where(row => row.Role == "tool").ToArray();
        Assert.Equal(["tool_search", "tool_describe", "tool_call"], results.Select(row => row.ToolName));
        Assert.Contains("kanban_create", results[0].Content);
        Assert.Contains("title", results[1].Content);
        Assert.Equal("change", results[2].ToolCallId);
        Assert.Equal(!allow, results[2].IsError);
        Assert.All(_provider.Requests, request =>
        {
            Assert.DoesNotContain("kanban_create", request.Tools);
            Assert.Contains("tool_search", request.Tools);
            Assert.Contains("tool_call", request.Tools);
            Assert.Contains("tool_describe", request.Tools);
        });
    }

    [Theory]
    [InlineData("""{"name":"kanban_create","arguments":{"title":false}}""")]
    [InlineData("""{"name":"kanban_create","arguments":{"title":"bad","schedule":true}}""")]
    [InlineData("""{"name":"skill_manage","arguments":{"name":"bad"}}""")]
    [InlineData("""{"name":"tool_call","arguments":{"name":"kanban_create"}}""")]
    public async Task ToolSearchDoesNotDelegateInvalidOrDirectActions(string payload)
    {
        _host.Configure(_host.Settings with { ToolSearch = true });
        RequestTool("tool_call", payload);
        var session = _host.CreateChat();
        int approvals = 0;
        await _host.SendAsync(session.Id, "Try it", new(Approve: (_, _) => Task.FromResult(++approvals > 0)), cancellationToken: Token);
        Assert.True(Assert.Single(_host.Store.Messages(session.Id), m => m.Role == "tool").IsError);
        Assert.Empty(_host.Board.List());
        Assert.Equal(0, approvals);
    }

    [Fact]
    public async Task ToolSearchNeverRetainsDefinitionsWhenPermissionChanges()
    {
        _host.Configure(_host.Settings with { ToolSearch = true });
        var session = _host.CreateChat();
        await _host.SendAsync(session.Id, "First", new(Approve: Allow), cancellationToken: Token);
        Assert.Contains("tool_search", _provider.Requests.Single().Tools);
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Board });
        RequestTool("tool_call", """{"name":"kanban_create","arguments":{"title":"No"}}""");
        await _host.SendAsync(session.Id, "Retry", new(Approve: Allow), cancellationToken: Token);
        Assert.DoesNotContain("tool_call", _provider.Requests.Last().Tools);
        Assert.Empty(_host.Board.List());
        Assert.DoesNotContain(_host.ContextBreakdown(session.Id, Token).Toolsets, row => row.Id == "tool_search");
    }
}
