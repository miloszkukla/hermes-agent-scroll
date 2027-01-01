using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string DraftSummary = "Check the release manifest";
    private const string DraftJson = """
        {"outcome":"Both files listed","verification":"Compare sizes","constraints":"Keep file names","boundaries":"Only docs","stop_when":"Ask if a file is missing"}
        """;

    private GoalContractRequest ContractRequest(string? id = null, long revision = 0, string text = "draft " + DraftSummary)
    {
        id ??= _host.CreateInteractiveChat(workspace: _workspace).Id;
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", DraftJson));
        return new(id, _workspace, "local", revision, GoalCommand.Parse(text));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task GoalContractHostSendsOnlyTheObjectiveAndReviewsBeforeSaving(int approve)
    {
        var request = ContractRequest();
        string id = request.SessionId;
        _host.Store.SaveDraft(id, "preserve this idea");
        _host.Store.Append(id, new ChatMessage("user", "private chat text"));
        List<ApprovalRequest> seen = [];
        var saved = await _host.ReviewGoalContractAsync(request, () => true, (review, ct) =>
        {
            seen.Add(review);
            Assert.True(_host.ChatInUse(id));
            Assert.Null(_host.Store.GetGoal(id));
            Assert.Contains(DraftSummary, review.Details);
            Assert.DoesNotContain("private chat text", review.Details);
            if (seen.Count == 1)
            {
                Assert.Empty(_routes);
                Assert.Equal("goal_draft_send", review.ToolName);
                Assert.Contains(_host.Settings.BaseUrl, review.Details);
                Assert.Contains("2048", review.Details);
            }
            else
            {
                Assert.Equal("goal_contract_save", review.ToolName);
                Assert.Contains("Only docs", review.Details);
                Assert.Contains("Ask if a file is missing", review.Details);
                Assert.Contains("Paused", review.Details);
                Assert.Equal(1, _host.Store.Usage().Requests);
            }
            return Task.FromResult(seen.Count <= approve);
        }, Token);

        Assert.Equal(approve == 0 ? 1 : 2, seen.Count);
        Assert.False(_host.ChatInUse(id));
        Assert.Equal("preserve this idea", _host.Store.Get(id)!.Draft);
        Assert.Equal("private chat text", Assert.Single(_host.Store.Messages(id)).Content);
        Assert.Equal(approve == 0 ? 0 : 1, _host.Store.Usage().Requests);
        Assert.Equal(0, _host.Store.Usage().UnknownUsageRequests);
        if (approve < 2)
        {
            Assert.Null(saved);
            Assert.Null(_host.Store.GetGoal(id));
        }
        else
        {
            Assert.NotNull(saved);
            Assert.Equal(GoalStatus.Paused, saved.Status);
            Assert.Equal(DraftSummary, saved.Objective);
            Assert.Equal(0, saved.TotalTurns);
            Assert.Equal(new GoalContract("Both files listed", "Compare sizes", "Keep file names", "Only docs",
                "Ask if a file is missing"), _host.Store.GetGoal(id)!.Contract);
        }
        if (approve == 0) Assert.Empty(_routes);
        else
        {
            var route = Assert.Single(_routes);
            Assert.False(route.AllowRequestRetries);
            Assert.Null(route.FastWindow);
            Assert.Null(route.ReasoningEffort);
            var (rows, tools) = Assert.Single(_provider.Requests);
            Assert.Empty(tools);
            Assert.Equal(["system", "user"], rows.Select(m => m.Role));
            Assert.Equal(JsonSerializer.Serialize(new { objective = DraftSummary }), rows[1].Content);
            Assert.DoesNotContain(_workspace, rows[0].Content);
            Assert.DoesNotContain("private chat text", rows[0].Content);
            Assert.Equal(15, _host.Store.Get(id)!.InputTokens);
            Assert.Equal(5, _host.Store.Get(id)!.OutputTokens);
        }
    }

    [Theory]
    [InlineData("before", "client")]
    [InlineData("before", "archive")]
    [InlineData("before", "settings")]
    [InlineData("before", "busy")]
    [InlineData("before", "queue")]
    [InlineData("before", "pause")]
    [InlineData("before", "absent")]
    [InlineData("before", "view")]
    [InlineData("after", "client")]
    [InlineData("after", "view")]
    [InlineData("after", "absent")]
    [InlineData("after", "queue")]
    [InlineData("after", "pause")]
    [InlineData("after", "settings")]
    public async Task GoalContractHostInvalidatesTheEntireReview(string point, string change)
    {
        var request = ContractRequest();
        string id = request.SessionId;
        bool here = true;
        int approvals = 0;
        using var other = new AgentHost(_profile);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _host.ReviewGoalContractAsync(request, () => here, (review, _) =>
        {
            approvals++;
            if ((point == "after") != (approvals == 2)) return Task.FromResult(true);
            switch (change)
            {
                case "client": _host.ConfigureTemporary(_host.Settings with { Model = "other" }); break;
                case "archive": _host.Store.Archive(id, true); break;
                case "settings": _profile.Save(_profile.Load() with { Model = "different" }); break;
                case "busy": _host.Store.SaveDraft(id, "Another version"); break;
                case "queue": _host.Store.EnqueueInput(id, "Queued", []); break;
                case "pause": _host.Pause.Engage(); break;
                case "view": here = false; break;
                case "absent":
                    var temporary = other.Store.SetGoal(id, "Transient", 1);
                    other.Store.ClearGoal(id, temporary.Revision);
                    break;
            }
            return Task.FromResult(true);
        }, Token));
        Assert.Equal(point == "after" ? 2 : 1, approvals);
        Assert.Equal(point == "after" ? 1 : 0, _provider.Requests.Count);
        Assert.Equal(point == "after" ? 1 : 0, _host.Store.Usage().Requests);
        Assert.Null(_host.Store.GetGoal(id));
        Assert.False(_host.ChatInUse(id));
    }

    [Theory]
    [InlineData("model")]
    [InlineData("workspace")]
    [InlineData("temporary-key")]
    [InlineData("route")]
    [InlineData("credential")]
    [InlineData("multiline")]
    [InlineData("queue")]
    [InlineData("stale")]
    public async Task GoalContractHostRefusesBeforeAnyPaidDecision(string reason)
    {
        var request = ContractRequest();
        string id = request.SessionId;
        switch (reason)
        {
            case "model": request = request with { Model = "other" }; break;
            case "workspace": request = request with { Workspace = null }; break;
            case "temporary-key": _host.ConfigureTemporary(_host.Settings, "temporary"); break;
            case "route": _host.Configure(_host.Settings with { BaseUrl = "https://another.invalid/v1" }); break;
            case "credential": request = request with { Command = GoalCommand.Parse("draft Review sk-fixtureonly000000000") }; break;
            case "multiline": request = request with { Command = GoalCommand.Parse("draft One\nMore") }; break;
            case "queue": _host.Store.EnqueueInput(id, "One", []); break;
            case "stale": request = request with { ExpectedRevision = 1 }; break;
        }
        int reviews = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ReviewGoalContractAsync(request, () => true,
            (_, _) => Task.FromResult(++reviews > 0), Token));
        Assert.Equal(0, reviews);
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
        Assert.False(_host.ChatInUse(id));
    }

    [Fact]
    public async Task GoalContractHostDeclinedReplacementAndInvalidOutputPreserveTheOldGoal()
    {
        string id = _host.CreateChat(workspace: _workspace).Id;
        var old = _host.SaveGoal(id, 0, "Previous", ["Existing detail"], 3);
        var request = ContractRequest(id, old.Revision);
        bool hasPrevious = false;
        Assert.Null(await _host.ReviewGoalContractAsync(request, () => true, (decision, _) =>
        {
            if (decision.ToolName == "goal_draft_send") return Task.FromResult(true);
            hasPrevious = decision.Details.Contains("Existing detail", StringComparison.Ordinal);
            return Task.FromResult(false);
        }, Token));
        Assert.True(hasPrevious);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "private diagnostic reply"));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.ReviewGoalContractAsync(request, () => true, Allow, Token));
        Assert.DoesNotContain("private diagnostic", failure.ToString());
        Assert.Equal(old.Revision, _host.Store.GetGoal(id)!.Revision);
        Assert.Empty(_host.Store.Messages(id));
        Assert.Equal(2, _host.Store.Usage().Requests);
        Assert.Equal(0, _host.Store.Usage().UnknownUsageRequests);
    }
}
