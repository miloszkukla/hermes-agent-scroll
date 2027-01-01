using Hermes.Application;
using Hermes.Core;
using Hermes.Routines;

namespace Hermes.Cli.Tests;

public sealed class TerminalSuggestionTests
{
    private static Task<int> Follow(CliFixture f, TerminalDialogue terminal, StringWriter output) =>
        f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "--yes"], f.Token);

    [Fact]
    public async Task StarterReviewCanBeDeclinedAndNoSuggestionIsScheduledImplicitly()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var declined = await f.RunWith("/suggest catalog\nn\n/quit\n", true, "chat", "--yes");
        Assert.Contains(host.StarterSuggestionReview(), declined.Error);
        Assert.Empty(host.Routines.Suggestions());
        var run = await f.RunWith("/suggest catalog\ny\n/suggestions catalog\ny\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Added 4 starter suggestions", run.Error);
        Assert.Contains("Added 0 starter suggestions", run.Error);
        Assert.Contains("Requires a connected mailbox", run.Error);
        Assert.Equal(2, run.Error.Split("Allow once?").Length - 1);
        var currently = host.Routines.Suggestions();
        Assert.Equal(4, currently.Count);
        foreach (var item in currently) Assert.Contains(item.Id, run.Error);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task AcceptReviewsAnEligibleDraftThenLeavesTheOtherPositionsStable()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        host.AddStarterSuggestions();
        var rows = host.Routines.Suggestions().ToList();
        var daily = rows.Single(item => item.Title == "Daily briefing");
        var weekly = rows.Single(item => item.Title == "Weekly review");
        int first = rows.IndexOf(daily) + 1;
        int other = rows.IndexOf(weekly) + 1;
        var run = await f.RunWith($"/suggest\n/suggest accept {first}\nn\n/suggestions add {first}\ny\n" +
            $"/suggestions dismiss {other}\ny\n/quit\n", true, "chat", "--yes");
        Assert.Equal(3, run.Error.Split("Allow once?").Length - 1);
        Assert.Contains("No routine was created", run.Error);
        Assert.Contains(daily.Draft.Prompt, run.Error);
        Assert.Contains($"Dismissed suggestion {weekly.Id}", run.Error);
        var job = Assert.Single(host.Routines.List());
        Assert.Equal(daily.Draft.Prompt, job.Prompt);
        Assert.Equal(job.Id, host.Routines.AcceptedRoutineId(daily.Id));
        Assert.Equal(0, job.RunCount);
        Assert.Equal(2, host.Routines.Suggestions().Count);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ExactTitleAndIdWorkWithoutListingButNumbersRequireAScreenAndBlockedSourcesCannotSchedule()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var items = host.AddStarterSuggestions();
        var weekly = items.Single(item => item.Title == "Weekly review");
        var run = await f.RunWith("/suggest accept 1\n/suggest accept Weekly review\n" +
            $"/suggest reject {weekly.Id}\nn\n/suggest dismiss Weekly review\ny\n/quit\n", true, "chat", "--yes");
        Assert.Contains("displayed list", run.Error);
        Assert.Contains("Requires connected tasks", run.Error);
        Assert.Contains("Dismissal declined", run.Error);
        Assert.Equal(2, run.Error.Split("Allow once?").Length - 1);
        Assert.Null(host.Routines.FindSuggestion(weekly.Id));
        Assert.Empty(host.Routines.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ChangingChatsForgetsTheLocalListAndNoNumbersAreImplicitCommands()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var old = host.CreateChat();
        host.AddStarterSuggestions();
        var run = await f.RunWith("/suggest\n/new Other\n/suggest dismiss 1\n1\n/quit\n", true, "chat", "-r", old.Id);
        Assert.Contains("displayed list", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Equal("1", Assert.Single(f.Requests).Messages[^1].Content);
        Assert.Equal(4, host.Routines.Suggestions().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentRemovalCannotShiftANumberOrCommitAStaleReview(bool afterPreview)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        host.AddStarterSuggestions();
        var pending = host.Routines.Suggestions().ToList();
        var selected = pending.Single(item => item.Title == "Daily briefing");
        var run = Follow(f, terminal, output);
        terminal.Send("/suggest");
        await terminal.ExpectAsync("Use /suggest accept NUMBER");
        string accept = "/suggest accept " + (pending.IndexOf(selected) + 1);
        if (afterPreview)
        {
            terminal.Send(accept);
            var review = await terminal.ExpectAsync("Allow once?");
            Assert.Contains(selected.Draft.Prompt, review);
        }
        Assert.True(host.Routines.DismissSuggestion(selected));
        terminal.Send(afterPreview ? "y" : accept, "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(afterPreview ? 1 : 0, terminal.ToString().Split("Allow once?").Length - 1);
        Assert.DoesNotContain("Scheduled routine", terminal.ToString());
        Assert.Equal(pending.Where(item => item != selected).Select(item => item.Id), host.Routines.Suggestions().Select(item => item.Id));
        Assert.Empty(host.Routines.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ClearReviewsOnlyAcceptedReceiptsAndDoesNotDeleteTheirRoutines()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var entries = host.AddStarterSuggestions();
        var daily = entries.Single(item => item.Title == "Daily briefing");
        var weekly = entries.Single(item => item.Title == "Weekly review");
        string id = host.CommitRoutine(host.PreviewSuggestion(daily));
        Assert.True(host.Routines.DismissSuggestion(weekly));
        var decline = await f.RunWith("/suggestions clear\nn\n/quit\n", true, "chat", "--yes");
        Assert.Contains(daily.Id, decline.Error);
        Assert.Contains(id, decline.Error);
        Assert.DoesNotContain(weekly.Id, decline.Error);
        Assert.Equal(id, host.Routines.AcceptedRoutineId(daily.Id));
        var run = await f.RunWith("/suggestions clear\ny\n/suggest clear\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Cleared 1 acceptance", run.Error);
        Assert.Contains("No accepted suggestions", run.Error);
        Assert.Null(host.Routines.AcceptedRoutineId(daily.Id));
        Assert.Equal(2, host.Routines.Suggestions().Count);
        Assert.False(host.Routines.CanSuggest(weekly.DedupKey));
        Assert.Equal(id, Assert.Single(host.Routines.List()).Id);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ClearCannotRemoveNewReceiptsAcceptedWhileAwaitingTheOperator()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var rows = host.AddStarterSuggestions();
        var daily = rows.Single(item => item.Title == "Daily briefing");
        host.CommitRoutine(host.PreviewSuggestion(daily));
        var later = host.Routines.Suggest("Weekly checklist", "Review the release.", "catalog", "catalog:weekly-check",
            new RoutineDraft("Weekly checklist", "Review the latest release.", "0 9 * * 1", "UTC"));
        Assert.NotNull(later);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = Follow(f, terminal, output);
        terminal.Send("/suggest clear");
        var review = await terminal.ExpectAsync("Allow once?");
        Assert.DoesNotContain(later.Id, review);
        host.Routines.CommitCreation(host.Routines.ReviewSuggestion(later));
        terminal.Send("y", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.DoesNotContain("Cleared ", terminal.ToString());
        Assert.Equal(2, host.Routines.AcceptedSuggestionIds().Count);
        Assert.Equal(2, host.Routines.List().Count);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("n", 0, 0)]
    [InlineData("y\nn", 1, 0)]
    [InlineData("y\ny", 1, 1)]
    public async Task FromChatHasIndependentProviderAndStorageDecisions(string responses, int calls, int proposals)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        File.WriteAllText(Path.Combine(f.Workspace, "status.md"), "Progress made.");
        var chat = host.CreateChat(workspace: f.Workspace);
        var read = new ToolCall("read1", "read_file", """{"path":"status.md"}""");
        f.Answer = (request, _) => Task.FromResult(request.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "The project is making progress.")
            : new ChatMessage("assistant", "", [read]));
        await host.SendAsync(chat.Id, "Summarize status.md", new(Approve: (_, _) => Task.FromResult(true)), cancellationToken: f.Token);
        Assert.False(Assert.Single(host.Store.Messages(chat.Id), row => row.Role == "tool").IsError);
        Assert.Empty(host.Routines.Suggestions());
        f.Requests.Clear();
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant",
            """{"name":"Project status digest","schedule":"every weekday at 8am","prompt":"Summarize status.md"}"""));
        var run = await f.RunWith($"/suggestions from-chat\n{responses}\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains("evaluate_routine", run.Error);
        Assert.Equal(calls + 1, run.Error.Split("Allow once?").Length - 1);
        Assert.Equal(calls, f.Requests.Count);
        if (calls > 0)
        {
            Assert.Empty(Assert.Single(f.Requests).Tools);
            Assert.Contains("save_routine_suggestion", run.Error);
            Assert.Contains("Summarize status.md", run.Error);
        }
        Assert.Equal(proposals, host.Routines.Suggestions().Count);
        Assert.Empty(host.Routines.List());
    }
}
