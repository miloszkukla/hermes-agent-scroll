using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalSideQuestionTests
{
    [Theory]
    [InlineData("/btw", true)]
    [InlineData("  /BTW   question", true)]
    [InlineData("/btw\ttopic", true)]
    [InlineData("/btw-limit", false)]
    [InlineData("How does /btw work?", false)]
    public void SideQuestionLinesStayOutOfEditorRecall(string text, bool expected) =>
        Assert.Equal(expected, TerminalEditor.IsPrivateCommand(text));

    [Fact]
    public void TerminalBoundsKeepUnicodeCharactersIntactAndSuppressHiddenFormatting()
    {
        Assert.False(TerminalText.ValidId("worker\U000e0001"));
        Assert.False(TerminalText.ValidNote("note\u202e"));
        Assert.True(TerminalText.ValidNote("What about 🪴?"));
        Assert.Equal("ab…", TerminalText.Visible("ab🪴cd", [], 4));
        Assert.Equal("a🪴…", TerminalText.Visible("a🪴cd", [], 4));
        Assert.Equal("a b", TerminalText.Visible("a\U000e0001b", []));
    }

    [Fact]
    public async Task PrivateSideQuestionUsesAReadOnlySnapshotAndPreservesStagedFilesAndSkills()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A guide", "Unused guidance");
        var file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending file");
        f.Answer = (request, _) => Task.FromResult(new ChatMessage("assistant", request.Tools.Count == 0
            ? "Side reply\npassword=private-raw" : "Main reply", Reasoning: "provider-private"));
        var result = await f.RunWith($"First\n/skill guide\n/attach {file}\n/btw What changed?\nSecond\n/quit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(3, f.Requests.Count);
        var side = f.Requests[1];
        Assert.Empty(side.Tools);
        Assert.All(side.Messages, row => Assert.Empty(row.Attachments ?? []));
        var input = side.Messages[^1].Content;
        Assert.Contains("First", input);
        Assert.Contains("Main reply", input);
        Assert.Contains("What changed?", input);
        Assert.DoesNotContain("Pending file", input);
        Assert.DoesNotContain("Unused guidance", input);
        Assert.DoesNotContain("profile-private", input);
        Assert.Equal("stored-model", side.Options.Model);
        Assert.Contains("Side answer", result.Error);
        Assert.Contains("Side reply", result.Error);
        Assert.DoesNotContain("Side reply", result.Out);
        Assert.DoesNotContain("private-raw", result.Error);
        Assert.DoesNotContain("provider-private", result.Out + result.Error);

        var submitted = f.Requests[2].Messages.Last(row => row.Role == "user");
        Assert.Equal("note.md", Assert.Single(submitted.Attachments!).Name);
        Assert.Contains("Unused guidance", submitted.Content);
        Assert.EndsWith("Second", submitted.Content);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = Assert.Single(host.Store.List());
        var history = host.Store.Messages(chat.Id);
        Assert.Equal(2, history.Count(row => row.Role == "user"));
        Assert.Equal(2, history.Count(row => row.Role == "assistant"));
        foreach (var rows in new[] { history, f.Requests[2].Messages })
            Assert.DoesNotContain(rows, row => row.Content.Contains("Side reply") || row.Content.Contains("What changed?"));
    }

    [Fact]
    public async Task PrivateResumeUsesTheChosenModelAndReportsNoProviderDetailsOnFailure()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat("Bound");
        f.Answer = (_, _) => throw new InvalidOperationException("private-raw");
        var result = await f.RunWith("/btw What happened?\n/quit\n", true, "chat", "-r", chat.Id, "--model", "selected-model");
        Assert.Equal(0, result.Code);
        Assert.Contains("Side question unavailable", result.Error);
        Assert.DoesNotContain("private-raw", result.Out + result.Error);
        Assert.Equal("selected-model", Assert.Single(f.Requests).Options.Model);
        Assert.Empty(host.Store.Messages(chat.Id));
    }

    [Fact]
    public async Task RejectedAndEmptyQuestionsDoNotBecomeTurnsOrActivateSkills()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "btw", "--description", "Separate skill", "Never invoked");
        var result = await f.RunWith("/btw\n  /BTW topic\n/btw --cancel\n/quit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Use /btw QUESTION", result.Error);
        Assert.Contains("resume a chat", result.Error);
        Assert.Contains("No side question", result.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task InvalidInputReferencesAndSensitiveTextNeverReachAProvider()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat("Bound");
        string[] invalid = ["@file:note.md", "review @folder:docs", "password=private-raw", "line\u001b[0m", "--cancel extra",
            new string('a', 4001), new string('界', 2731)];
        var lines = string.Concat(invalid.Select(value => "/btw " + value + "\n"));
        var result = await f.RunWith(lines + "/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Equal(0, result.Code);
        Assert.Contains("text only", result.Error);
        Assert.Contains("sensitive text", result.Error);
        Assert.Contains("4,000", result.Error);
        Assert.DoesNotContain("private-raw", result.Error);
        Assert.Empty(f.Requests);
        Assert.Empty(host.Store.Messages(chat.Id));
    }

    [Fact]
    public async Task PausedSideQuestionDoesNotDisplaceHeldInput()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("First\n/pause break\nHold\n/btw Why?\n/pause off\n/draft\n/quit\n", true, "chat");
        Assert.Contains("Side question unavailable while paused", result.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("Hold", f.Requests[^1].Messages.Last(row => row.Role == "user").Content);
    }

    [Fact]
    public async Task ScriptingDoesNotDispatchSideCalls()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat("Bound");
        var refused = await f.RunWith("/btw private\n/quit\n", false, "chat", "--interactive", "-r", chat.Id, "--yes");
        Assert.Contains("interactive terminal", refused.Error);
        Assert.Empty(f.Requests);
        await f.Ok("chat", "-r", chat.Id, "-q", "/btw main");
        var row = Assert.Single(f.Requests).Messages.Last(m => m.Role == "user");
        Assert.Equal("/btw main", row.Content);
    }

    [Fact]
    public async Task TerminalLoopPublishesOnceWithoutTouchingTheParentCancellationSource()
    {
        using var log = new StringWriter();
        using var parent = new CancellationTokenSource();
        var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var side = new TerminalSideQuestions(log, TestContext.Current.CancellationToken);
        CancellationToken request = default;
        await side.StartAsync(token => { request = token; return source.Task; }, true);
        await side.StartAsync(_ => throw new InvalidOperationException(), true);
        Assert.Contains("already pending", log.ToString());
        await parent.CancelAsync();
        Assert.False(request.IsCancellationRequested);
        source.SetResult("Standalone reply");
        await side.Pending!;
        Assert.DoesNotContain("Standalone reply", log.ToString());
        side.Publish();
        side.Publish();
        Assert.Equal(1, log.ToString().Split("Standalone reply").Length - 1);
        Assert.Null(side.Pending);
    }

    [Fact]
    public async Task CancelSuppressesLateRepliesAndAllowsAnotherQuestion()
    {
        using var log = new StringWriter();
        using var side = new TerminalSideQuestions(log, TestContext.Current.CancellationToken);
        var ignored = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken first = default;
        await side.StartAsync(token => { first = token; return ignored.Task; }, true);
        var wait = side.Pending!;
        side.Cancel(notify: true);
        Assert.True(first.IsCancellationRequested);
        Assert.Null(side.Pending);
        await wait.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await side.StartAsync(_ => Task.FromResult("New reply"), true);
        ignored.SetResult("Obsolete");
        side.Publish();
        Assert.Contains("New reply", log.ToString());
        Assert.DoesNotContain("Obsolete", log.ToString());
    }
}
