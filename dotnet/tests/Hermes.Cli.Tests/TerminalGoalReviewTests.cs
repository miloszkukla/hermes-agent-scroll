using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;
using static Hermes.Cli.Tests.TerminalGoalFixture;

namespace Hermes.Cli.Tests;

public sealed class TerminalGoalReviewTests
{
    [Fact]
    public async Task RealBridgeMakesOneToolFreeRequestSavesPausedAndReviewsRunSeparately()
    {
        using var term = new TerminalGoalFixture { Handler = null, Answer = (i, code) => i == 4 ? "" : code };
        const string proposal = """
            {"outcome":"Both archives are ready","verification":"Read both file lists","constraints":"Preserve the changelog","boundaries":"Only the release folder","stop_when":"An archive is absent"}
            """;
        term.Home.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", proposal));
        var result = await term.RunAsync([Draft, "/goal contract", "/goal resume"]);
        Assert.True(result.Code == 0, result.Error);
        var call = Assert.Single(term.Home.Requests);
        Assert.Empty(call.Tools);
        Assert.Equal(2, call.Messages.Count);
        Assert.Contains(Objective, call.Messages.Last().Content);
        Assert.Equal(4, term.Codes.Count);
        Assert.Contains("Charges may apply", term.Screens[1]);
        Assert.Contains("Save this paused goal?", term.Screens[2]);
        Assert.Contains("Run this goal with the reviewed contract?", term.Screens[3]);
        Assert.Contains(Proposal.Describe(), result.Out.ReplaceLineEndings("\n"));
        Assert.DoesNotContain(proposal, result.Out + result.Error);
        using var host = new AgentHost(term.Home.Profile, term.Home.CreateProvider);
        string id = Assert.Single(host.Store.List()).Id;
        var goal = host.CurrentGoal(id)!;
        Assert.Equal(GoalStatus.Paused, goal.Status);
        Assert.Equal(Proposal, goal.Contract);
        Assert.Equal(0, goal.TotalTurns);
        Assert.Empty(host.Store.Messages(id));
    }

    [Fact]
    public async Task ApprovedInlineStartStillNeedsAnExactRunReview()
    {
        using var term = new TerminalGoalFixture { Handler = null, Answer = (i, code) => i == 3 ? "" : code };
        var result = await term.RunAsync(["/goal --max-turns 7 Check inventory\nVerification: Read labels"]);
        Assert.Equal(3, term.Codes.Count);
        Assert.Contains("Goal paused. No turn started.", result.Out);
        Assert.Contains("Verification   Read labels", term.Screens[2]);
        Assert.Contains("7 agent turns", term.Screens[2]);
        Assert.Empty(term.Home.Requests);
    }

    [Theory]
    [InlineData("/goal set Replace old goal")]
    [InlineData("/goal Replace old goal")]
    [InlineData("/goal -- Literal replacement")]
    [InlineData("/goal contract clear")]
    [InlineData("/goal clear")]
    public async Task DeclinedReplacementKeepsTheEntireContract(string line)
    {
        using var term = new TerminalGoalFixture { Handler = null, Answer = (_, _) => "" };
        using var host = new AgentHost(term.Home.Profile, term.Home.CreateProvider);
        string id = host.CreateInteractiveChat(workspace: term.Home.Workspace).Id;
        host.Store.SetGoal(id, Objective, 5, ["Check version"], contract: Proposal);
        var result = await term.RunAsync([line, "/goal show"], "--resume", id);
        Assert.Contains(Proposal.Outcome, Assert.Single(term.Screens));
        Assert.Contains(Proposal.Verification, result.Out);
        var saved = host.CurrentGoal(id)!;
        Assert.Equal(Proposal, saved.Contract);
        Assert.Equal("Check version", Assert.Single(saved.Criteria));
        Assert.Equal(Objective, saved.Objective);
        Assert.Empty(term.Home.Requests);
    }

    [Fact]
    public async Task AConcurrentEditDuringReviewWins()
    {
        using var term = new TerminalGoalFixture { Handler = null };
        using var host = new AgentHost(term.Home.Profile, term.Home.CreateProvider);
        string id = host.CreateInteractiveChat(workspace: term.Home.Workspace).Id;
        var goal = host.Store.SetGoal(id, Objective, 5, ["Check version"], contract: Proposal);
        term.Answer = (_, code) =>
        {
            host.Store.EditGoal(id, goal.Revision, "Newer objective");
            return code;
        };
        var result = await term.RunAsync(["/goal contract verification Inspect archive"], "--resume", id);
        Assert.Single(term.Codes);
        Assert.Contains("Goal review stopped", result.Error);
        var saved = host.CurrentGoal(id)!;
        Assert.Equal(Proposal, saved.Contract);
        Assert.Equal("Newer objective", saved.Objective);
        Assert.Empty(term.Home.Requests);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(17)]
    [InlineData(25)]
    public async Task PartialPastesCannotStartASecondControl(int split)
    {
        const string paste = "\u001b[200~/goal draft abc\r\u001b[201~";
        using var term = new TerminalGoalFixture { Tail = paste[..split], Answer = (_, _) => "" };
        var result = await term.RunAsync([Draft, paste[split..]]);
        Assert.Single(term.Codes);
        Assert.Empty(term.Requests);
        Assert.Contains("Paste ignored", result.Error);
        Assert.Empty(term.Home.Requests);
    }

    [Theory]
    [InlineData("paste")]
    [InlineData("stale")]
    [InlineData("resize")]
    [InlineData("foreground")]
    [InlineData("yes")]
    public async Task StaleOrUnauthenticatedKeysCannotSave(string mode)
    {
        using var term = new TerminalGoalFixture();
        term.Answer = (n, code) =>
        {
            if (n != 3) return code;
            if (mode == "resize") term.Size = (72, 16);
            if (mode == "foreground") term.Foreground = false;
            return mode switch
            {
                "paste" => "\u001b[200~" + code + "\u001b[201~",
                "stale" => term.Codes[1],
                "yes" => "yes",
                _ => code
            };
        };
        var result = await term.RunAsync([Draft]);
        Assert.Equal(3, term.Codes.Count);
        Assert.Equal(0, term.Saved);
        Assert.Empty(term.Home.Requests);
        if (mode == "foreground") Assert.Contains("Ending chat input", result.Error);
    }

    [Theory]
    [InlineData("/goal draft")]
    [InlineData("/goal contract unknown value")]
    [InlineData("/goal contract clear invalid")]
    [InlineData("/goal set Verification:")]
    [InlineData("/goal set Package\u2028Verification: check build")]
    [InlineData("/goal set Package\u2029Verification: check build")]
    [InlineData("/goal set Package\u0085Verification: check build")]
    [InlineData("/q /goal draft objective")]
    [InlineData("/s /goal contract clear")]
    [InlineData("/btw /goal draft objective")]
    [InlineData("/bg /goal contract clear")]
    [InlineData("  /GOAL DRAFT   objective")]
    public async Task ControlFormsStayOutOfScriptsAndHistory(string line)
    {
        using var term = new TerminalGoalFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        Assert.False(TerminalEditor.IsPrivateCommand("//goal draft quote"));
        var result = await term.Home.Run("chat", "--query", line);
        Assert.NotEqual(0, result.Code);
        Assert.Empty(term.Home.Requests);
        using var host = new AgentHost(term.Home.Profile, term.Home.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Theory]
    [InlineData("--yes")]
    [InlineData("--model", "different")]
    [InlineData("--reasoning", "high")]
    public async Task TemporaryOverridesCannotDraft(params string[] args)
    {
        using var term = new TerminalGoalFixture();
        await term.RunAsync([Draft], args);
        Assert.Empty(term.Codes);
        Assert.Empty(term.Requests);
        Assert.Empty(term.Home.Requests);
    }
}
