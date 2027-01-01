using System.Text.Json;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string RepeatRequest = "Summarize status.md";
    private const string RepeatRead = """{"path":"status.md"}""";
    private const string RepeatProposal =
        """{"name":"Project status digest","schedule":"every weekday at 8am","prompt":"Summarize status.md"}""";

    private string RepeatChat(string request = RepeatRequest, string answer = "The build is green.",
        string tool = "read_file", string args = RepeatRead, string receipt = """{"content":"private tool output"}""",
        bool failed = false)
    {
        File.WriteAllText(Path.Join(_workspace, "status.md"), "local-only file text");
        var chat = _host.CreateChat(workspace: _workspace, model: "parent-model");
        _host.Store.AppendBatch(chat.Id, [
            new("user", "A different private turn"),
            new("assistant", "An earlier answer"),
            new("user", request),
            new("assistant", "", [new ToolCall("read", tool, args)]),
            new("tool", receipt, ToolCallId: "read", ToolName: tool, IsError: failed),
            new("assistant", answer, Reasoning: "private reasoning")]);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", RepeatProposal));
        return chat.Id;
    }

    [Fact]
    public async Task RepeatTaskReviewIsExactAndNoRegularTurnEverOffersOrSchedulesWork()
    {
        File.WriteAllText(Path.Join(_workspace, "status.md"), "local-only file text");
        File.WriteAllText(Path.Join(_workspace, "AGENTS.md"), "private guidance");
        _host.ConfigureTemporary(_host.Settings, "synthetic-direct-credential");
        var chat = _host.CreateChat(workspace: _workspace, model: "parent-model");
        RequestTool("read_file", RepeatRead);
        await _host.SendAsync(chat.Id, RepeatRequest, new(Approve: Allow), cancellationToken: Token);
        Assert.Equal(2, _provider.Requests.Count);
        Assert.Empty(_host.Routines.Suggestions());
        _provider.Requests.Clear();
        _routes.Clear();
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", RepeatProposal));
        _host.Store.SaveDraft(chat.Id, "private draft");
        var messages = JsonSerializer.Serialize(_host.Store.Messages(chat.Id));
        List<ApprovalRequest> reviews = [];
        List<(int Calls, int Pending, bool Busy)> stages = [];
        var result = await _host.SuggestRoutineAsync(chat.Id, (review, _) =>
        {
            reviews.Add(review);
            stages.Add((_provider.Requests.Count, _host.Routines.Suggestions().Count, _host.ChatInUse(chat.Id)));
            return Task.FromResult(true);
        }, Token);

        Assert.Contains("Saved suggestion", result);
        Assert.Equal(["evaluate_routine", "save_routine_suggestion"], reviews.Select(r => r.ToolName));
        Assert.Equal([(0, 0, true), (1, 0, true)], stages);
        var call = Assert.Single(_provider.Requests);
        var route = Assert.Single(_routes);
        var review = reviews[0].Details;
        Assert.Empty(call.Tools);
        Assert.Equal(["system", "user"], call.Messages.Select(m => m.Role));
        Assert.Equal("parent-model", route.Model);
        Assert.Equal("synthetic-direct-credential", route.ApiKey);
        Assert.False(route.AllowRequestRetries);
        Assert.Equal(512, route.MaxOutputTokens);
        Assert.Contains(route.BaseUrl, review);
        Assert.Contains(route.Model, review);
        Assert.Contains("Unpriced", review);
        Assert.Contains(call.Messages[0].Content, review);
        Assert.EndsWith(call.Messages[1].Content, review);
        Assert.Contains(RepeatRequest, review);
        Assert.Contains("After tool", review);
        Assert.DoesNotContain(_workspace, call.Messages[1].Content);
        Assert.DoesNotContain("private", call.Messages[1].Content);
        Assert.DoesNotContain("local-only", review);
        Assert.DoesNotContain("synthetic-direct-credential", review);
        var suggestion = Assert.Single(_host.Routines.Suggestions());
        Assert.Contains(suggestion.Id, result);
        Assert.Equal("usage", suggestion.Source);
        Assert.Matches("^[0-9a-f]{64}$", suggestion.DedupKey);
        Assert.Equal("Project status digest", suggestion.Title);
        Assert.Equal("every weekday at 8am", suggestion.Draft.Schedule);
        Assert.Equal(_workspace, suggestion.Draft.Workspace);
        Assert.Null(suggestion.Draft.Delivery);
        Assert.False(suggestion.Draft.CatchUp);
        Assert.Contains(RepeatRequest, suggestion.Draft.Prompt);
        Assert.DoesNotContain("After tool", suggestion.Draft.Prompt);
        Assert.Contains(suggestion.Draft.Prompt, reviews[1].Details);
        Assert.Contains(suggestion.Draft.Schedule, reviews[1].Details);
        Assert.Contains(_workspace, reviews[1].Details);
        Assert.Null(_host.RepeatTaskBlocker(suggestion));
        Assert.Equal(messages, JsonSerializer.Serialize(_host.Store.Messages(chat.Id)));
        Assert.Equal("private draft", _host.Store.Get(chat.Id)!.Draft);
        Assert.Empty(_host.Routines.List());
        Assert.False(_host.ChatInUse(chat.Id));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RepeatTaskDeclineNeverStoresASuggestion(int stage)
    {
        var id = RepeatChat();
        int calls = 0;
        var result = await _host.SuggestRoutineAsync(id, (_, _) => Task.FromResult(++calls < stage), Token);
        Assert.Contains("declined", result);
        Assert.Equal(stage, calls);
        Assert.Equal(stage - 1, _provider.Requests.Count);
        Assert.Equal((stage - 1) * 15, _host.Store.Get(id)!.InputTokens);
        Assert.Empty(_host.Routines.Suggestions());
        Assert.Empty(_host.Routines.List());
    }

    [Fact]
    public async Task RepeatTaskDoesNotAskAgainForTheSamePendingOrDismissedTask()
    {
        var id = RepeatChat();
        var result = await _host.SuggestRoutineAsync(id, Allow, Token);
        Assert.Contains("Saved suggestion", result);
        var suggestion = Assert.Single(_host.Routines.Suggestions());
        File.WriteAllText(Path.Join(_workspace, "status.md"), "updated regularly");
        Assert.Null(_host.RepeatTaskBlocker(suggestion));
        Assert.Contains("already suggested", await _host.SuggestRoutineAsync(id, Allow, Token));
        Assert.True(_host.Routines.DismissSuggestion(suggestion));
        Assert.Contains("already suggested", await _host.SuggestRoutineAsync(RepeatChat(), Allow, Token));
        Assert.Single(_provider.Requests);
        Assert.Empty(_host.Routines.Suggestions());
        Assert.Empty(_host.Routines.List());
    }
}
