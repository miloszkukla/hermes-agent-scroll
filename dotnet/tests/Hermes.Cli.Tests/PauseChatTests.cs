using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class PauseChatTests
{
    [Theory]
    [InlineData("off")]
    [InlineData("RESUME")]
    [InlineData("stop")]
    [InlineData("disengage")]
    public async Task PrivatePauseKeepsTheOriginalReasonAndDoesNotSendOnResume(string alias)
    {
        using var f = new CliFixture();
        var result = await f.RunWith($"/pause repair\n/pause\n/pause status\n/status\nHold this\n/pause {alias}\n/quit\n",
            true, "chat");
        Assert.Equal(0, result.Code);
        Assert.Equal(4, result.Out.Split("Hermes is paused (repair)").Length - 1);
        Assert.Contains("Hermes resumed.", result.Out);
        Assert.Contains("use /draft", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.False(host.Pause.IsPaused);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task PrivatePauseCanRemainInEffectAfterAnExistingHomePauseEnds()
    {
        using var f = new CliFixture();
        await f.Ok("pause", "--all", "--reason", "maintenance");
        var result = await f.RunWith("/pause\n/quit\n", true, "chat");
        Assert.Contains("Both pauses are active", result.Out);
        await f.Ok("resume", "--all");
        var state = new DispatchPause(f.Profile).Read();
        Assert.True(state.ProfilePaused);
        Assert.False(state.GlobalPaused);
    }

    [Fact]
    public async Task SlashResumeSelectsAChatAndCannotLiftAnEmergencyPause()
    {
        using var f = new CliFixture();
        string id = (await f.Ok("-z", "First", "--json")).Json.GetProperty("session_id").GetString()!;
        await f.Ok("pause", "--all", "--reason", "maintenance");
        var result = await f.RunWith($"/resume {id}\n/pause off\n/pause --all\n/retry\nSecond\n/quit\n", true, "chat");
        Assert.Contains("resume --all", result.Out);
        Assert.Contains("outside the chat", result.Error);
        Assert.Single(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.True(host.Pause.Read().GlobalPaused);
        Assert.False(host.Pause.Read().ProfilePaused);
        Assert.Equal(id, Assert.Single(host.Store.List()).Id);
        Assert.Equal("First", Assert.Single(host.Store.Messages(id), m => m.Role == "user").Content);
    }

    [Fact]
    public async Task HeldInputSurvivesStatusAndRepeatedChecksWithFilesAndSkillsIntact()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A guide", "Pending instructions.");
        string file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending file");
        var lines = $"/attach {file}\n/skill guide\n/pause\nMy question\n/status\n/draft\n\n/pause off\n/draft\n/quit\n";
        var result = await f.RunWith(lines, true, "chat");
        Assert.Equal(0, result.Code);
        var message = Assert.Single(f.Requests).Messages[^1];
        Assert.Contains("Pending instructions.", message.Content);
        Assert.EndsWith("My question", message.Content);
        Assert.Equal("note.md", Assert.Single(message.Attachments!).Name);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = Assert.Single(host.Store.List());
        Assert.Empty(session.Draft);
        Assert.Single(host.Store.Messages(session.Id), m => m.Role == "user");
    }

    [Fact]
    public async Task AnExternalPauseDuringATurnAllowsItToFinishAndHoldsTheNextTurn()
    {
        using var f = new CliFixture();
        var pause = new DispatchPause(f.Profile);
        f.Answer = (_, _) =>
        {
            if (f.Requests.Count == 1) pause.Engage("maintenance");
            return Task.FromResult(new ChatMessage("assistant", "Done."));
        };
        var result = await f.RunWith("First\nSecond\n/pause off\n/draft\n/quit\n", true, "chat");
        Assert.Contains("Not sent", result.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal(["First", "Second"], f.Requests[^1].Messages.Where(m => m.Role == "user").Select(m => m.Content));
    }

    [Fact]
    public async Task HeldInputBlocksChatSwitchUntilExplicitlySubmittedToOriginal()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("/pause\nPrivate prompt\n/new Other\n/pause off\n/draft\n/quit\n", true, "chat");
        Assert.Contains("Resolve the pending /draft", result.Error);
        Assert.Equal("Private prompt", Assert.Single(f.Requests).Messages[^1].Content);
    }

    [Fact]
    public async Task HeldInputBlocksModelChangeWithoutLosingTheOriginalPrompt()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("/pause\nPrivate prompt\n/model other\n/pause off\n/draft\n/quit\n", true, "chat");
        Assert.Contains("Resolve the pending /draft", result.Error);
        var call = Assert.Single(f.Requests);
        Assert.Equal("stored-model", call.Options.Model);
        Assert.Equal("Private prompt", call.Messages[^1].Content);
    }

    [Fact]
    public async Task NewInputReplacesAHeldDraftWithoutReplayingIt()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("/pause\nFirst\nSecond\n/pause off\nReplacement\n/draft\n/quit\n", true, "chat");
        Assert.Contains("no unsent", result.Error);
        Assert.Equal("Replacement", Assert.Single(f.Requests).Messages[^1].Content);
    }

    [Theory]
    [InlineData("/pause off")]
    [InlineData("/quit")]
    [InlineData("Read @file:missing.md")]
    public async Task HeldCommandLineQuestionsStayLiteralWhenRetried(string query)
    {
        using var f = new CliFixture();
        await f.Ok("pause");
        var result = await f.RunWith("/pause off\n/draft\n/quit\n", true, "chat", "-q", query);
        Assert.Equal(query, Assert.Single(f.Requests).Messages[^1].Content);
        Assert.DoesNotContain("Allow once?", result.Error);
    }

    [Fact]
    public async Task RedirectedInteractiveInputCannotChangeOrInspectAPrivatePause()
    {
        using var f = new CliFixture();
        await f.Ok("pause", "--reason", "operator-private");
        var result = await f.RunWith("/pause off\n/status\n/pause status\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.Contains("interactive private local chat", result.Error);
        Assert.DoesNotContain("operator-private", result.Out + result.Error);
        Assert.True(new DispatchPause(f.Profile).IsPaused);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PausedReferencePromptsWaitForFreshApprovalAndReviewCurrentContents()
    {
        using var f = new CliFixture();
        string path = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(path, "Fresh file");
        var result = await f.RunWith("/pause\nRead @file:note.md\n/pause off\n/draft\ny\n/quit\n", true,
            "chat", "--workspace", f.Workspace);
        Assert.Equal(1, result.Error.Split("Allow once?").Length - 1);
        Assert.True(result.Error.IndexOf("Not sent", StringComparison.Ordinal) < result.Error.IndexOf("Fresh file", StringComparison.Ordinal));
        var request = Assert.Single(f.Requests);
        Assert.Contains("Fresh file", request.Messages[^1].Content);
    }

    [Fact]
    public async Task HeldRewindReturnsToTheEditBeforeCreatingABranch()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("First\n/pause\n/rewind 1\nSecond\n/pause off\n/draft\nFinal edit\n/quit\n", true, "chat");
        Assert.Contains("Unsent draft\n  │ Second", result.Error);
        Assert.Equal(["First", "Final edit"], f.Requests.Select(r => r.Messages[^1].Content));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(2, host.Store.List().Count);
    }
}
