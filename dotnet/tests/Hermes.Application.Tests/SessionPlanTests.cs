using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task PlanFollowsTheCommittedTranscriptAcrossHostsBranchesAndCompression()
    {
        var chat = _host.CreateChat();
        RequestTool("todo_list", """{"todos":[{"id":"a","content":"Outline"},{"id":"b","content":"Edit","parent":"a"}]}""");
        await _host.SendAsync(chat.Id, "Plan", cancellationToken: Token);
        var branch = _host.Store.Branch(chat.Id);
        var last = _host.Store.Messages(chat.Id)[^1];
        _host.Store.Compact(chat.Id, last.Sequence, new("system", "Earlier steps"));
        _host.ReleaseChat(chat.Id);

        using var second = new AgentHost(_profile, _ => _provider);
        var saved = second.SavedPlan(chat.Id);
        Assert.NotNull(saved);
        Assert.Equal(1, saved.Revision);
        Assert.Equal("a", saved.Items[1].Parent);
        Assert.DoesNotContain(second.Store.ActiveMessages(chat.Id), m => m.ToolName == "todo_list");
        RequestTool("todo_list", """{"merge":true,"todos":[{"id":"b","status":"completed"}]}""");
        await second.SendAsync(chat.Id, "Finish", cancellationToken: Token);
        Assert.Equal(2, _host.SavedPlan(chat.Id)!.Revision);
        Assert.Equal("completed", _host.Activity(chat.Id).Plan[1].Status);
        Assert.Equal("pending", _host.Activity(branch.Id).Plan[1].Status);

        RequestTool("todo_list", """{"todos":[]}""");
        await _host.SendAsync(chat.Id, "Clear", cancellationToken: Token);
        Assert.Equal(3, second.SavedPlan(chat.Id)!.Revision);
        Assert.Empty(second.Activity(chat.Id).Plan);
        RequestTool("todo_list", "{}");
        await second.SendAsync(chat.Id, "Check", cancellationToken: Token);
        Assert.Empty(_host.Activity(chat.Id).Plan);
        Assert.Equal(3, _host.SavedPlan(chat.Id)!.Revision);
        Assert.Equal(2, second.Activity(branch.Id).Plan.Count);
        Assert.Null(second.SavedPlan(_host.CreateChat().Id));
    }

    [Fact]
    public async Task PlanUpdatesRehydrateBeforeUsingAlreadyCachedWorkspaceTools()
    {
        var id = _host.CreateChat().Id;
        RequestTool("todo_list", """{"todos":[{"id":"a","content":"First"}]}""");
        await _host.SendAsync(id, "Start", cancellationToken: Token);
        using var other = new AgentHost(_profile, _ => _provider);
        RequestTool("todo_list", """{"merge":true,"todos":[{"id":"b","content":"Next"}]}""");
        await other.SendAsync(id, "Update", cancellationToken: Token);
        RequestTool("todo_list", """{"merge":true,"todos":[{"id":"a","status":"done"}]}""");
        await _host.SendAsync(id, "Done", cancellationToken: Token);
        _host.Configure(_host.Settings with { Access = AccessMode.Chat });
        Assert.Equal(3, _host.SavedPlan(id)!.Revision);
        Assert.Equal(["First", "Next"], _host.Activity(id).Plan.Select(t => t.Content));
        Assert.Equal("completed", other.Activity(id).Plan[0].Status);
    }

    [Theory]
    [InlineData("todo", "{}")]
    [InlineData("todo_list", "{}")]
    [InlineData("tool_call", """{"name":"todo_list","arguments":{}}""")]
    [InlineData("tool_call", """{"calls":[{"name":"todo"}]}""")]
    public void PlanRequiresACompleteSuccessfulReceiptPairedWithTheRightBatch(string tool, string arguments)
    {
        var id = _host.CreateChat().Id;
        const string saved = """{"todos":[{"id":"one","content":"Original"}],"revision":9}""";
        const string other = """{"todos":[{"id":"two","content":"Ignore this"}],"revision":10}""";
        void Add(string name, string args, string content, bool error = false) => _host.Store.AppendBatch(id, [
            new("assistant", "", [new ToolCall("reused", name, args)]),
            new("tool", content, ToolCallId: "reused", IsError: error)
        ]);
        Add(tool, arguments, saved);
        Add("todo_list", "{}", """{"todos":[42],"revision":100}""");
        Add("todo_list", "{}", """{"todos":[],"revision":0}""");
        Add("todo_list", "{}", """{"todos":""");
        Add("todo_list", "{}", other, true);
        Add("read_file", "{}", other);
        Add("tool_call", """{"calls":[{"name":"todo"},{"name":"read_file"}]}""", other);
        _host.Store.Append(id, new("tool", other, ToolCallId: "orphan", ToolName: "todo_list"));
        Assert.Equal("Original", Assert.Single(_host.Activity(id).Plan).Content);
        Assert.Equal(9, _host.SavedPlan(id)!.Revision);
        Add("todo_list", "{}", """{"todos":[],"revision":10}""");
        Assert.Empty(_host.SavedPlan(id)!.Items);
        Assert.Equal(10, _host.SavedPlan(id)!.Revision);
        _host.DeleteChat(id);
        Assert.Null(_host.SavedPlan(id));
    }
}
