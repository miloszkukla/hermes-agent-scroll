using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class GoalCommandTests
{
    [Fact]
    public async Task GoalCanBeSavedEditedAndRunAfterRestartWithExplicitBudget()
    {
        using var f = new CliFixture();
        var prepared = await f.RunWith("/goal set Review release\n/subgoal add Check archives\n" +
            "/goal add Check website\n/goal remove 2\n/goal edit Verify release\n/subgoal list\n/quit\n", true, "chat");
        Assert.Contains("1. Check archives", prepared.Out);
        Assert.Empty(f.Requests);
        var status = (await f.Ok("sessions", "goal", "latest", "--json")).Json;
        var id = status.GetProperty("sessionId").GetString()!;
        var stored = status.GetProperty("goal");
        Assert.Equal("Verify release", stored.GetProperty("objective").GetString());
        Assert.Equal("Check archives", Assert.Single(stored.GetProperty("criteria").EnumerateArray()).GetString());
        Assert.Equal("Paused", stored.GetProperty("status").GetString());
        Assert.False(stored.TryGetProperty("runId", out _));
        f.Answer = (request, _) => Task.FromResult(new ChatMessage("assistant",
            request.Messages[0].Content.StartsWith("Evaluate the user's standing goal", StringComparison.Ordinal)
                ? """{"verdict":"done","reason":"Both entries present.","evidence":["The release ships both Windows and Linux archives."]}"""
                : "The release ships both Windows and Linux archives."));
        var run = await f.RunWith("/goal continue 2\ny\n/goal status\n/activity\n/quit\n", true, "chat", "-r", id);
        Assert.Contains("2 agent turns", run.Error);
        Assert.Contains("Allow once?", run.Error);
        Assert.Contains("Goal turn 1/2", run.Error);
        Assert.Contains("Done  ·  1/2 turns", run.Out);
        Assert.Contains("No saved plan", run.Out);
        Assert.DoesNotContain("verdict", run.Out);
        Assert.Equal(2, f.Requests.Count);
        Assert.Empty(f.Requests[1].Tools);
        Assert.Contains("Check archives", f.Requests[0].Messages.Last().Content);
        var plan = await f.Ok("sessions", "plan", id);
        Assert.Contains("No saved plan", plan.Out);
    }

    [Fact]
    public async Task GoalDeclineHasNoImplicitYesAndKeepsOriginalCriteria()
    {
        using var f = new CliFixture();
        var run = await f.RunWith("/goal --max-turns 2 Check release\nn\n/goal add List files\n" +
            "/goal -- pause indexing\nn\n/goal resume 8\nn\n/goal show\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Goal paused. No turn started.", run.Out);
        Assert.Contains("Replace the current goal", run.Error);
        Assert.Contains("8 agent turns", run.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var row = Assert.Single(host.Store.List());
        var goal = host.CurrentGoal(row.Id)!;
        Assert.Equal(2, goal.MaxTurns);
        Assert.Equal("Check release", goal.Objective);
        Assert.Equal("List files", Assert.Single(goal.Criteria));
        Assert.Equal(0, goal.TotalTurns);
        Assert.Equal(GoalStatus.Paused, goal.Status);
    }

    [Fact]
    public async Task GoalResetRequiresConfirmationAndClearsPreviousCriteria()
    {
        using var f = new CliFixture();
        await f.RunWith("/goal set Write draft\n/subgoal add Linux\n/goal set Prepare slides\ny\n" +
            "/goal clear\nn\n/quit\n", true, "chat");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var row = Assert.Single(host.Store.List());
        var goal = host.CurrentGoal(row.Id)!;
        Assert.Equal("Prepare slides", goal.Objective);
        Assert.Empty(goal.Criteria);
        await f.RunWith("/goal cancel\ny\n/quit\n", true, "chat", "-r", row.Id);
        Assert.Null(host.CurrentGoal(row.Id));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/goal pause all")]
    [InlineData("/goal continue -1")]
    [InlineData("/goal resume 251")]
    [InlineData("/goal --max-turns 250")]
    [InlineData("/goal gate add command")]
    [InlineData("/goal wait 123")]
    [InlineData("/goal clear now")]
    [InlineData("/goal draft")]
    [InlineData("/subgoal remove 0")]
    [InlineData("/subgoal list later")]
    [InlineData("/goal --unknown")]
    public async Task InvalidGoalControlsCannotStartAChatOrDispatch(string command)
    {
        using var f = new CliFixture();
        await f.RunWith(command + "\n/quit\n", true, "chat");
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }
}
