using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalTemplateTests
{
    private const string Fields = "custom-reminder what=\"Stretch {time} at lunch\" time=7:05 recurrence=weekdays deliver=local";

    [Fact]
    public async Task DiscoveryAndTheFieldFormNeedNoModelOrChat()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var run = await f.RunWith("/blueprint\n/bp custom-reminder\nTake a break\n\nweekends\n\nn\n/quit\n",
            true, "chat", "--yes");
        Assert.Equal(0, run.Code);
        Assert.Contains("Routine blueprints", run.Error);
        Assert.Contains("custom-reminder", run.Error);
        Assert.Contains("what (Text)", run.Error);
        Assert.Contains("time (Time)", run.Error);
        Assert.Contains("recurrence (Weekdays)", run.Error);
        Assert.Contains("everyday, weekdays, weekends", run.Error);
        Assert.Equal(1, run.Error.Split("deliver (Enum)").Length - 1);
        Assert.Contains("deliver [local]", run.Error);
        Assert.Contains("Remind the user: Take a break", run.Error);
        Assert.Contains("Allow once?", run.Error);
        Assert.Contains("No routine was created.", run.Error);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task VerbatimReviewThenOneCommitDoesNotRunOrModifyTheCurrentChat()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat("Selected", f.Workspace);
        host.Store.SaveDraft(chat.Id, "Preserve draft");
        host.Store.EnqueueInput(chat.Id, "Preserve queue", []);
        var run = await f.RunWith($"/bp {Fields}\ny\n/cron\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.True(run.Code == 0, run.Error);
        var job = Assert.Single(host.Routines.List());
        Assert.Contains($"Scheduled routine {job.Id}", run.Error);
        Assert.Contains(job.Id, run.Out);
        Assert.Equal("5 7 * * 1-5", job.Schedule);
        Assert.Equal("Remind the user: Stretch {time} at lunch", job.Prompt);
        Assert.Contains(job.Prompt, run.Error);
        Assert.Contains(job.Schedule, run.Error);
        Assert.Equal(1, run.Error.Split("Allow once?").Length - 1);
        Assert.Null(job.Draft.Delivery);
        Assert.Null(job.Draft.Workspace);
        Assert.Equal(0, job.RunCount);
        Assert.NotNull(job.NextRunAt);
        Assert.Equal("Preserve draft", host.Store.Get(chat.Id)!.Draft);
        Assert.Equal("Preserve queue", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task PartialFieldsKeepValidDefaultsAndUnsubmittedEditsCanBeCancelled()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var run = await f.RunWith("/bp custom-reminder\n/cancel\n/blueprint custom-reminder what='Write a note'\ny\n/quit\n",
            true, "chat", "--yes");
        Assert.Contains("Blueprint cancelled", run.Error);
        Assert.Equal(1, run.Error.Split("Allow once?").Length - 1);
        var job = Assert.Single(host.Routines.List());
        Assert.Equal("0 14 * * *", job.Schedule);
        Assert.Equal("Remind the user: Write a note", job.Prompt);
        Assert.Null(job.Draft.Delivery);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/bp custom-reminder\n")]
    [InlineData("/blueprint " + Fields + "\n")]
    [InlineData("/suggestions catalog\n")]
    public async Task EndOfInputLeavesFormOrReviewUncommitted(string commands)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var run = await f.RunWith(commands, true, "chat", "--yes");
        Assert.True(run.Code == 0, run.Error);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Routines.Suggestions());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/bp custom-reminder time=28:10")]
    [InlineData("/bp custom-reminder deliver=origin")]
    [InlineData("/bp custom-reminder deliver=unavailable-example")]
    [InlineData("/blueprint custom-reminder what=X what=Y")]
    [InlineData("/blueprint custom-reminder extra=field")]
    [InlineData("/blueprint custom-reminder recurrence=someday")]
    [InlineData("/blueprint custom-reminder what=\"unterminated")]
    [InlineData("/suggestions approve")]
    [InlineData("/suggest rejected 5")]
    public async Task InvalidInputNeverBecomesAPromptOrAnApproval(string line)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var run = await f.RunWith(line + "\n/quit\n", true, "chat", "--yes");
        Assert.True(run.Code == 0, run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Routines.Suggestions());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task HeldTextAndPendingAttachmentsStayOutOfTheReviewAndRemainAvailable()
    {
        using var f = new CliFixture();
        var path = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(path, "Pending attachment text");
        var run = await f.RunWith($"/attach {path}\n/bp {Fields}\ny\nOriginal prompt\n/pause\nWaiting\n" +
            $"/pause off\n/bp {Fields}\nn\n/draft\n/exit\n", true, "chat", "--yes");
        Assert.Contains("Scheduled routine", run.Error);
        Assert.Contains("No routine was created", run.Error);
        Assert.DoesNotContain("Pending attachment text", run.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("note.md", Assert.Single(f.Requests[0].Messages[^1].Attachments!).Name);
        Assert.Equal("Original prompt", f.Requests[0].Messages[^1].Content);
        Assert.Equal("Waiting", f.Requests[1].Messages[^1].Content);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal("Remind the user: Stretch {time} at lunch", Assert.Single(host.Routines.List()).Prompt);
    }

    [Fact]
    public async Task ProviderChangeDuringReviewCannotBeAccepted()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "--yes"], f.Token);
        terminal.Send("/bp " + Fields);
        var review = await terminal.ExpectAsync("Allow once?");
        Assert.Contains("stored-model", review);
        f.Profile.Save(f.Profile.Load() with { Model = "changed-model" });
        terminal.Send("y", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Contains("changed", terminal.ToString());
        Assert.Empty(host.Routines.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task CancellingAReviewNeverCreatesTheRoutine()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "--yes"], cts.Token);
        terminal.Send("/bp " + Fields);
        await terminal.ExpectAsync("Allow once?");
        cts.Cancel();
        Assert.Equal(130, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Empty(host.Routines.List());
        Assert.Empty(f.Requests);
    }
}
