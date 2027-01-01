using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;
using static Hermes.Cli.Tests.TerminalGoalFixture;

namespace Hermes.Cli.Tests;

public sealed class TerminalGoalContractTests
{
    [Theory]
    [InlineData(1, 0, 0, 0)]
    [InlineData(2, 1, 0, 0)]
    [InlineData(3, 1, 1, 0)]
    [InlineData(0, 1, 1, 1)]
    public async Task BlankChatNeedsCreationThenSendThenSave(int decline, int sessions, int sent, int saved)
    {
        using var term = new TerminalGoalFixture { Answer = (i, code) => i == decline ? "" : code };
        var result = await term.RunAsync([Draft]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(decline == 0 ? 3 : decline, term.Codes.Count);
        Assert.Distinct(term.Codes);
        Assert.All(term.Codes, code => Assert.DoesNotContain(code, result.Out + result.Error));
        Assert.Contains("empty New chat will remain", term.Screens[0]);
        Assert.DoesNotContain(Objective, term.Screens[0]);
        Assert.Equal(sent, term.Sent);
        Assert.Equal(saved, term.Saved);
        Assert.Empty(term.Home.Requests);
        using var host = new AgentHost(term.Home.Profile, term.Home.CreateProvider);
        var rows = host.Store.List();
        Assert.Equal(sessions, rows.Count);
        if (sessions == 0) return;
        var chat = Assert.Single(rows);
        Assert.Equal("New chat", chat.Title);
        Assert.Empty(host.Store.Messages(chat.Id));
        var request = Assert.Single(term.Requests);
        Assert.Equal(chat.Id, request.SessionId);
        Assert.Equal(term.Home.Workspace, request.Workspace);
        Assert.Null(request.Model);
        Assert.Equal(0, request.ExpectedRevision);
        Assert.Equal(new GoalCommand(GoalAction.Draft, Objective), request.Command);
        Assert.Contains(Objective, term.Screens[1]);
        if (sent == 1)
        {
            Assert.Contains("Drafting a completion contract", result.Error);
            Assert.Contains(Proposal.Describe(), term.Screens[2].ReplaceLineEndings("\n"));
        }
        Assert.Equal(saved == 1, result.Out.Contains(Proposal.Outcome, StringComparison.Ordinal));
        Assert.DoesNotContain("Goal turn", result.Error);
    }

    [Theory]
    [InlineData("outcome Ready to release")]
    [InlineData("verification Check release inventory")]
    [InlineData("constraints Preserve formats")]
    [InlineData("boundaries Only project documents")]
    [InlineData("stop_when An archive is absent")]
    [InlineData("clear outcome")]
    [InlineData("clear")]
    public async Task ContractEditsAreOfflineAndUseOriginalBindingAndRevision(string edit)
    {
        using var term = new TerminalGoalFixture { Answer = (_, _) => "" };
        using var host = new AgentHost(term.Home.Profile, term.Home.CreateProvider);
        string id = host.CreateInteractiveChat(workspace: term.Home.Workspace).Id;
        var goal = host.SaveGoal(id, 0, "Previous", ["Criterion"], 7);
        var result = await term.RunAsync(["/goal contract " + edit], "--resume", id);
        Assert.Contains("Goal unchanged", result.Out);
        Assert.Equal("Previous", host.CurrentGoal(id)!.Objective);
        var request = Assert.Single(term.Requests);
        Assert.Equal(goal.Revision, request.ExpectedRevision);
        Assert.Equal(id, request.SessionId);
        Assert.Equal(term.Home.Workspace, request.Workspace);
        Assert.Equal(new GoalCommand(GoalAction.ContractEdit, edit), request.Command);
        Assert.Single(term.Codes);
        Assert.Empty(term.Home.Requests);
        Assert.Empty(host.Store.Messages(id));
    }

    [Theory]
    [InlineData("/goal set Review release\nVerification: Compare archives", GoalAction.Set, null)]
    [InlineData("/goal --max-turns 7 Review release\nVerified by: Compare archives", GoalAction.Start, 7)]
    [InlineData("/goal Review release\nProof: Compare archives", GoalAction.Start, null)]
    public async Task InlineFieldsEnterTheSaveReviewBeforeAnyRun(string line, GoalAction action, int? turns)
    {
        using var term = new TerminalGoalFixture { Answer = (i, code) => i == 2 ? "" : code };
        var result = await term.RunAsync([line]);
        var command = Assert.Single(term.Requests).Command;
        Assert.Equal(action, command.Action);
        Assert.Equal("Review release", command.Text);
        Assert.Equal(turns, command.Turns);
        Assert.Equal("Compare archives", command.Contract?.Verification);
        Assert.Contains("Verification   Compare archives", term.Screens[1]);
        Assert.Contains("Goal unchanged", result.Out);
        Assert.Empty(term.Home.Requests);
    }

    [Fact]
    public async Task LongReviewNeedsEveryPageAndEveryDecision()
    {
        using var term = new TerminalGoalFixture
        {
            Size = (72, 14),
            Handler = async (request, current, approve, token) =>
            {
                string body = string.Join('\n', Enumerable.Range(1, 62).Select(i => "Review item " + i));
                await approve(Send(body), token);
                return null;
            }
        };
        var result = await term.RunAsync([Draft]);
        string text = string.Join('\n', term.Screens);
        Assert.Contains("Review item 1\n", text.ReplaceLineEndings("\n"));
        Assert.Contains("Review item 62", text);
        Assert.Contains(term.Codes, code => code.StartsWith("NEXT ", StringComparison.Ordinal));
        Assert.Equal(2, term.Codes.Count(code => code.StartsWith("GOAL ", StringComparison.Ordinal)));
        Assert.Distinct(term.Codes);
        Assert.DoesNotContain("Review item", result.Out + result.Error);
        Assert.Empty(term.Home.Requests);
    }

    [Fact]
    public async Task CurrentAndCancelledReviewsDoNotRaceTheEditor()
    {
        using var term = new TerminalGoalFixture { Answer = (index, code) => index == 1 ? code : "wait" };
        Task<bool>? pending = null;
        term.Handler = (request, current, approve, token) =>
        {
            pending = approve(Send(), token);
            return Task.FromResult<SessionGoal?>(null);
        };
        var result = await term.RunAsync([Draft, "/goal contract"]);
        Assert.Contains("No completion contract is saved", result.Out);
        Assert.Equal(2, term.Screens.Count);
        Assert.NotNull(pending);
        Assert.True(pending.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(term.Home.Requests);
    }

    [Fact]
    public async Task CtrlCStopsAPendingRequestButKeepsThePrompt()
    {
        using var term = new TerminalGoalFixture();
        bool cancelled = false;
        term.Handler = async (request, current, approve, token) =>
        {
            if (!await approve(Send(), token)) return null;
            cancelled = term.App.Interrupt();
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            return null;
        };
        var result = await term.RunAsync([Draft, "/goal show"]);
        Assert.True(cancelled);
        Assert.Contains("Goal review interrupted", result.Error);
        Assert.Contains("No goal set", result.Out);
        Assert.Equal(2, term.Codes.Count);
        Assert.Empty(term.Home.Requests);
    }
}
