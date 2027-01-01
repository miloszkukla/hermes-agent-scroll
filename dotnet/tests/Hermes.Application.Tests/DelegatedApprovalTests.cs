using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task DelegatedScopeInTheApprovalMatchesEachChildsFirstRequest()
    {
        const string key = "synthetic+\"parent-secret&<>";
        var route = new SubagentRoute(ProviderKind.Responses, "http://localhost:9999/v1", "reader", "");
        _host.Configure(_host.Settings with { Subagents = route, DisabledToolsets = Toolset.Planning }, key);
        var session = _host.CreateChat(workspace: _workspace);
        var tasks = new[]
        {
            new { goal = "Check file", context = "Read " + key, tools = new[] { "read_file", "todo_list" } },
            new { goal = "Think only", context = "No tools", tools = Array.Empty<string>() }
        };
        var args = JsonSerializer.Serialize(new { tasks = JsonSerializer.Serialize(tasks) });
        _provider.Respond = (rows, _) => Task.FromResult(rows[^1].Content switch
        {
            "Private parent prompt" => new ChatMessage("assistant", "", [new ToolCall("batch", "delegate_task", args)]),
            _ => new ChatMessage("assistant", "Done")
        });
        int approvals = 0;
        var callbacks = new TurnCallbacks(Approve: (request, _) =>
        {
            approvals++;
            Assert.Equal("delegate_task", request.ToolName);
            var sections = request.Details.Split("\n\n", 2);
            Assert.StartsWith("Model: ", sections[0]);
            Assert.Contains("Additional provider charges", sections[0]);
            var json = sections[1];
            var preview = JsonElement.Parse(json).GetProperty("tasks");
            Assert.Equal("Read ***", preview[0].GetProperty("context").GetString());
            Assert.Equal("read_file", Assert.Single(preview[0].GetProperty("tools").EnumerateArray()).GetString());
            Assert.Empty(preview[1].GetProperty("tools").EnumerateArray());
            return Task.FromResult(true);
        });
        await _host.SendAsync(session.Id, "Private parent prompt", callbacks, cancellationToken: Token);

        Assert.Equal(1, approvals);
        var reader = Assert.Single(_provider.Requests, request => request.Messages[^1].Content.StartsWith("Check file", StringComparison.Ordinal));
        var thinker = Assert.Single(_provider.Requests, request => request.Messages[^1].Content.StartsWith("Think only", StringComparison.Ordinal));
        Assert.Equal("Check file\nRead ***", reader.Messages[^1].Content);
        Assert.Equal("read_file", Assert.Single(reader.Tools));
        Assert.Empty(thinker.Tools);
        Assert.DoesNotContain(reader.Messages.Concat(thinker.Messages), message =>
            message.Content.Contains(key, StringComparison.Ordinal) || message.Content.Contains("Private parent prompt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneInvalidDelegatedTaskPreventsApprovalOfTheWholeBatch()
    {
        var session = _host.CreateChat(workspace: _workspace);
        RequestTool("delegate_task", """{"tasks":[{"goal":"Inspect A"},{"goal":"Inspect B","tools":["terminal"]}]}""");
        int approvals = 0;
        var callbacks = new TurnCallbacks(Approve: (_, _) =>
        {
            approvals++;
            return Task.FromResult(false);
        });
        await _host.SendAsync(session.Id, "Invalid fan-out", callbacks, cancellationToken: Token);

        Assert.Equal(0, approvals);
        Assert.Equal(2, _provider.Requests.Count);
        var error = _host.Store.Messages(session.Id)[^2];
        Assert.Equal("tool", error.Role);
        Assert.True(error.IsError);
        Assert.Contains("permitted tools", error.Content);
    }
}
