using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoalContractHostCancellationKeepsOwnershipUntilAnUncooperativeProviderSettles(bool dispose)
    {
        var request = ContractRequest();
        string id = request.SessionId;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        using var owner = new AgentHost(_profile, _ => _provider);
        var entered = Signal();
        var release = Signal();
        _provider.Respond = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(limit.Token);
            return new("assistant", DraftJson);
        };
        int decisions = 0;
        var response = owner.ReviewGoalContractAsync(request, () => true,
            (_, _) => Task.FromResult(Interlocked.Increment(ref decisions) > 0), caller.Token);
        try
        {
            await entered.Task.WaitAsync(limit.Token);
            if (dispose) owner.Dispose();
            else await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response.WaitAsync(limit.Token));
            Assert.True(_host.ChatInUse(id));
            Assert.Equal(1, _host.Store.Usage().UnknownUsageRequests);
            Assert.Throws<IOException>(() => _host.SaveGoal(id, 0, "Competing writer", []));
        }
        finally { release.TrySetResult(); }
        while (_host.ChatInUse(id)) await Task.Delay(10, limit.Token);
        Assert.Equal(1, decisions);
        Assert.Null(_host.Store.GetGoal(id));
        Assert.Empty(_host.Store.Messages(id));
        Assert.Equal(1, _host.Store.Usage().Requests);
        Assert.Equal(0, _host.Store.Usage().UnknownUsageRequests);
        Assert.Equal(15, _host.Store.Get(id)!.InputTokens);
    }

    [Fact]
    public async Task GoalContractHostManualProposalNeedsNoProviderAndRetainsOtherFieldsAndCriteria()
    {
        var request = ContractRequest(text: "set Publish the manifest\nverify: Compare bytes\nscope: Only docs\nblocked: Ask first");
        string id = request.SessionId;
        var goal = await _host.ReviewGoalContractAsync(request, () => true, Allow, Token);
        Assert.NotNull(goal);
        Assert.Equal("Publish the manifest", goal.Objective);
        Assert.Equal(new GoalContract(Verification: "Compare bytes", Boundaries: "Only docs", StopWhen: "Ask first"), goal.Contract);
        goal = GoalCommand.Parse("add Verify the table").Apply(_host, id, goal);
        Assert.NotNull(goal);
        var edit = ContractRequest(id, goal.Revision, "contract constraints Preserve labels");
        var changed = await _host.ReviewGoalContractAsync(edit, () => true, Allow, Token);
        Assert.NotNull(changed);
        Assert.Equal(goal.Contract! with { Constraints = "Preserve labels" }, changed.Contract);
        Assert.Equal(["Verify the table"], changed.Criteria);
        var clear = ContractRequest(id, changed.Revision, "contract clear stop_when");
        var cleared = await _host.ReviewGoalContractAsync(clear, () => true, Allow, Token);
        Assert.NotNull(cleared);
        Assert.Equal(changed.Contract! with { StopWhen = "" }, cleared.Contract);
        var reset = ContractRequest(id, cleared.Revision, "contract clear");
        var resetGoal = await _host.ReviewGoalContractAsync(reset, () => true, Allow, Token);
        Assert.NotNull(resetGoal);
        Assert.Null(resetGoal.Contract);
        Assert.Equal(["Verify the table"], resetGoal.Criteria);
        Assert.Empty(_routes);
        Assert.Empty(_host.Store.Messages(id));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("stale")]
    [InlineData("run")]
    public async Task GoalContractHostRunningRequiresASeparateCurrentReviewAndOrderedEvidence(string decision)
    {
        var request = ContractRequest();
        var goal = await _host.ReviewGoalContractAsync(request, () => true, Allow, Token);
        Assert.NotNull(goal);
        string id = request.SessionId;
        const string result = "I added the two missing file names to the manifest.";
        const string check = "The size check reports no differences in either archive.";
        _provider.Respond = (rows, _) => Task.FromResult(new ChatMessage("assistant",
            CheckingGoal(rows) ? JsonSerializer.Serialize(new
            {
                verdict = "done", reason = "Both entries are supported", evidence = new[] { result, check }
            }) : result + " " + check));
        int reviews = 0;
        Task<bool> Decide(ApprovalRequest prompt, CancellationToken _)
        {
            reviews++;
            Assert.Equal("goal_contract_run", prompt.ToolName);
            Assert.Contains("Compare sizes", prompt.Details);
            Assert.Contains("Ask if a file is missing", prompt.Details);
            if (decision == "stale") _host.Store.SaveDraft(id, "New draft");
            return Task.FromResult(decision != "decline");
        }
        Task<GoalOutcome?> Run() => _host.RunGoalAsync(id, goal.Revision, new(Approve: Decide), Token);
        if (decision == "stale") await Assert.ThrowsAsync<InvalidOperationException>(Run);
        else if (decision == "decline") Assert.Null(await Run());
        else
        {
            var completed = await Run();
            Assert.NotNull(completed);
            Assert.Equal(GoalStatus.Done, completed.Goal.Status);
            Assert.Equal(goal.Contract, completed.Goal.Contract);
            Assert.Equal(1, completed.Goal.TotalTurns);
            Assert.Equal(3, _provider.Requests.Count);
            var (rows, tools) = _provider.Requests.Last();
            Assert.True(CheckingGoal(rows));
            Assert.Empty(tools);
            using var json = JsonDocument.Parse(rows[^1].Content);
            Assert.Equal("Only docs", json.RootElement.GetProperty("contract").GetProperty("boundaries").GetString());
        }
        Assert.Equal(1, reviews);
        if (decision != "run")
        {
            Assert.Single(_provider.Requests);
            Assert.Empty(_host.Store.Messages(id));
            Assert.Equal(GoalStatus.Paused, _host.Store.GetGoal(id)!.Status);
        }
    }

    [Theory]
    [InlineData("/goal draft")]
    [InlineData("   /GOAL \t draft some task")]
    [InlineData("/goal contract clear")]
    [InlineData("/goal set outcome: Ship report")]
    [InlineData("/goal --max-turns 2 verify: Compare it")]
    [InlineData("/goal summary\nstop when: Wait")]
    public void GoalContractHostReservesSensitiveControlsBeforeDispatch(string line) =>
        Assert.True(GoalCommand.IsContractControl(line));

    [Theory]
    [InlineData("draft")]
    [InlineData("contract outcome")]
    [InlineData("contract other value")]
    [InlineData("contract clear verification extra")]
    [InlineData("contract boundaries One\u202etwo")]
    [InlineData("set Goal\nverify:")]
    [InlineData("set verify: Compare")]
    public void GoalContractHostInvalidGrammarCannotBecomeAnObjective(string line) =>
        Assert.Throws<ArgumentException>(() => GoalCommand.Parse(line));
}
