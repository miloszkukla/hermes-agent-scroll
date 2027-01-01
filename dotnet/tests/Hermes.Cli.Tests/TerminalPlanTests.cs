using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalPlanTests
{
    private const string Markdown = "# Startup\n\n1. Measure the baseline.\n2. Add a startup test.";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlanningFromAFreshChatShowsExactlyWhatCanBeSavedAndNeverAltersHistory(bool approve)
    {
        using var f = new CliFixture();
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", Markdown));
        string choice = approve ? "yes" : "no";
        var run = await f.RunWith($"/plan Improve startup\n{choice}\n/activity\n/quit\n",
            true, "chat", "--workspace", f.Workspace, "--model", "chosen", "--yes");
        Assert.True(run.Code == 0, run.Error);
        var request = Assert.Single(f.Requests);
        Assert.Equal("chosen", request.Options.Model);
        Assert.Contains("Improve startup", request.Messages[^1].Content);
        Assert.Equal(["read_file", "search_files"], request.Tools.Select(tool => tool.Name).Order());
        Assert.Contains("No saved plan.", run.Out);
        Assert.Contains("save_plan", run.Error);
        Assert.Contains(Markdown, run.Error);
        Assert.Contains("Allow once?", run.Error);
        string plans = Path.Combine(f.Workspace, ".hermes", "plans");
        Assert.Contains(plans, run.Error);
        if (approve)
        {
            var path = Assert.Single(Directory.GetFiles(plans, "*.md"));
            Assert.Contains(path, run.Error);
            Assert.Contains(path, run.Out);
            Assert.Equal(Markdown, File.ReadAllText(path));
        }
        else
        {
            Assert.Contains("No file was saved", run.Error);
            Assert.Contains(Markdown, run.Out);
            Assert.False(Directory.Exists(plans));
        }
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = Assert.Single(host.Store.List());
        Assert.Equal(13, session.InputTokens);
        Assert.Equal(5, session.OutputTokens);
        Assert.Empty(host.Store.Messages(session.Id));
        Assert.Null(host.SavedPlan(session.Id));
    }

    [Fact]
    public async Task EmptyTaskCanUseThePrivateConversationAndReadOnlyAlwaysPreviews()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = host.CreateChat(workspace: f.Workspace);
        host.Store.Append(session.Id, new("user", "Improve startup"));
        host.Store.Append(session.Id, new("assistant", "Discuss cold launch", Reasoning: "hidden rationale"));
        var before = host.Store.Messages(session.Id);
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", Markdown));
        var run = await f.RunWith("/plan\n/exit\n", true, "chat", "-r", session.Id, "--read-only");
        var request = Assert.Single(f.Requests);
        Assert.Contains("Improve startup", request.Messages[^1].Content);
        Assert.Contains("Discuss cold launch", request.Messages[^1].Content);
        Assert.DoesNotContain("hidden rationale", request.Messages[^1].Content);
        Assert.Contains(Markdown, run.Out);
        Assert.Contains("Plan preview", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Empty(Directory.GetFileSystemEntries(f.Workspace));
        Assert.Equal(before, host.Store.Messages(session.Id));
    }

    [Fact]
    public async Task NoTaskAsksLocallyAndAnAmbiguousTaskCanAskWithoutOfferingToSave()
    {
        using var f = new CliFixture();
        var empty = await f.RunWith("/plan\n/exit\n", true, "chat");
        Assert.Contains("What would you like to plan", empty.Out);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", "QUESTION: Which command?"));
        var run = await f.RunWith("/plan A command\n/exit\n", true, "chat");
        Assert.Contains("Which command?", run.Out);
        Assert.DoesNotContain("QUESTION:", run.Out);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Empty(Directory.GetFileSystemEntries(f.Workspace));
        Assert.Single(f.Requests);
    }

    [Fact]
    public async Task ScreeningAPendingFileOrDraftDoesNotConsumeIt()
    {
        using var f = new CliFixture();
        var path = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(path, "pending file");
        var run = await f.RunWith($"/attach {path}\n/plan forbidden\nOriginal prompt\n/pause\nWaiting\n" +
            "/pause off\n/plan forbidden\n/draft\n/exit\n", true, "chat");
        Assert.Contains("detach pending files", run.Error);
        Assert.Contains("pending /draft", run.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("note.md", Assert.Single(f.Requests[0].Messages[^1].Attachments!).Name);
        Assert.Equal("Original prompt", f.Requests[0].Messages[^1].Content);
        Assert.Equal("Waiting", f.Requests[1].Messages[^1].Content);
        Assert.DoesNotContain("save_plan", run.Error);
    }

    [Fact]
    public async Task APrivateQueueAndSharedChatCannotBeUsedAsPlanningInputs()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var pending = host.CreateChat(workspace: f.Workspace);
        var shared = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        host.Store.EnqueueInput(pending.Id, "first", []);
        var held = await f.RunWith("/plan Review\n/exit\n", true, "chat", "-r", pending.Id);
        Assert.Contains("pending queue", held.Error);
        Assert.Single(host.Store.QueuedInputs(pending.Id));
        var rejected = await f.RunWith("/plan Review\n/exit\n", true, "chat", "-r", shared.Id);
        Assert.Contains("shared with API clients", rejected.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ExplicitProjectAndPrivateInteractiveFileAccessAreRequired()
    {
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { Workspace = null });
        var missing = await f.RunWith("/plan Review\n/exit\n", true, "chat");
        Assert.Contains("/workspace DIR", missing.Error);
        var chatOnly = await f.RunWith("/plan Review\n/exit\n", true, "chat", "--workspace", f.Workspace, "--chat-only");
        Assert.Contains("Read only or Ask", chatOnly.Error);
        var script = await f.RunWith("/plan Review\n/exit\n", false, "chat", "--interactive", "--workspace", f.Workspace);
        Assert.Contains("interactive private local", script.Error);
        var literal = await f.RunWith("/plan @file:note.md\n/exit\n", true, "chat", "--workspace", f.Workspace);
        Assert.Contains("plain-text task", literal.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Fact]
    public async Task ConnectedPlanCommandStaysLocalAndActivityStillDisplaysTheTaskList()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/plan do not forward\n/plan\n/activity\n/exit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(2, result.Error.Split("private local project chat").Length - 1);
        Assert.Contains("no available plan", result.Out);
        Assert.Empty(f.Requests);
    }
}
