using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalRetentionTests
{
    [Theory]
    [InlineData("/autoprune")]
    [InlineData("  /AUTOPRUNE  status")]
    [InlineData("/autoprune yes")]
    [InlineData("/autoprune invalid")]
    [InlineData("/q /autoprune on")]
    [InlineData("/queue edit 1 /autoprune off")]
    [InlineData("/steer /autoprune later")]
    public async Task PrivateControlsStayOutOfHistoryAndNeverReachABatchOrModel(string line)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch")
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("History retention", run.Out);
            Assert.DoesNotContain("[y/N]", run.Error);
        }
        Assert.Null(Receipt(f));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayAndApiManagedSessionsCannotInspectOrChangeTheLocalPolicy()
    {
        using var f = new CliFixture();
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/autoprune status\n/autoprune on\n/q /autoprune off\n/s /autoprune later\n/exit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(4, run.Error.Split("Type /autoprune").Length - 1);
        Assert.DoesNotContain("History retention", run.Out);
        Assert.DoesNotContain("[y/N]", run.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var shared = host.Store.Create("Shared", f.Workspace, apiManaged: true);
        var privateAttempt = await f.RunWith("/autoprune\n/autoprune off\n/quit\n", true, "chat", "-r", shared.Id);
        Assert.DoesNotContain("History retention", privateAttempt.Out);
        Assert.DoesNotContain("[y/N]", privateAttempt.Error);
        Assert.Empty(host.Store.Messages(shared.Id));
        Assert.Null(Receipt(f));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RetryingAnEarlierControlNeverOpensAReviewOrCallsTheModel()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.Append(chat.Id, new("user", "/autoprune on"));
        var result = await f.RunWith("/retry\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Contains("Type /autoprune", result.Error);
        Assert.DoesNotContain("[y/N]", result.Error);
        Assert.Single(host.Store.List());
        Assert.Null(Receipt(f));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task HeldQueueAllowsStatusOnlyAndNeverPromotesAnOldControl()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        var item = host.Store.EnqueueInput(chat.Id, "/autoprune on", []);
        host.Store.SaveDraft(chat.Id, "Preserve draft");
        var run = await f.RunWith("/q add /autoprune yes\n/q edit 1 /autoprune no\n/q drain\n/s /autoprune later\n" +
            "/autoprune status\n/autoprune off\n/quit\n", true, "chat", "-r", chat.Id, "--yes");
        Assert.Equal(4, run.Error.Split("Type /autoprune").Length - 1);
        Assert.Contains("History retention", run.Out);
        Assert.Contains("pending queue", run.Error);
        Assert.DoesNotContain("[y/N]", run.Error);
        var held = Assert.Single(host.Store.QueuedInputs(chat.Id));
        Assert.Equal(item.Id, held.Id);
        Assert.Equal(item.Text, held.Text);
        Assert.Equal("Preserve draft", host.Store.Get(chat.Id)!.Draft);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Null(Receipt(f));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("archived")]
    [InlineData("queued")]
    [InlineData("stale")]
    [InlineData("cancelled")]
    public async Task ASecondDecisionOrChatChangeWhileReadingTheTermsVoidsTheReview(string reason)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var run = f.App(terminal.Input, output, terminal, true)
            .RunAsync(["--home", f.Root, "chat", "-r", chat.Id, "--yes"], lifetime.Token);
        terminal.Send("/autoprune off");
        Assert.Contains("90", await terminal.ExpectAsync("Save Off for this profile?"));
        switch (reason)
        {
            case "archived": host.Store.Archive(chat.Id, true); break;
            case "queued": host.Store.EnqueueInput(chat.Id, "new pending input", []); break;
            case "stale": host.Retention.Apply(host.Retention.Review("later", f.Token), f.Token); break;
            case "cancelled": lifetime.Cancel(); break;
        }
        var expected = Receipt(f);
        if (reason != "cancelled") terminal.Send("yes", "/quit");
        Assert.Equal(reason == "cancelled" ? 130 : 0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(expected, Receipt(f));
        if (reason == "stale") Assert.Equal(RetentionChoice.Later, host.Retention.Status(f.Token).Choice);
        if (reason == "queued") Assert.Equal("new pending input", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveTurnInAnotherClientPreventsChangesBeforeAndAfterConsent(bool late)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Answer = (_, ct) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        };

        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var cli = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "-r", chat.Id], f.Token);
        if (late)
        {
            terminal.Send("/autoprune off");
            await terminal.ExpectAsync("Save Off for this profile?");
        }
        var turn = host.SendAsync(chat.Id, "foreground", cancellationToken: f.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
            if (late) terminal.Send("yes", "/quit");
            else terminal.Send("/autoprune status", "/autoprune off", "/quit");
            Assert.Equal(0, await cli.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
            Assert.Contains("idle prompt", terminal.ToString());
            Assert.DoesNotContain("History retention", output.ToString());
            if (!late) Assert.DoesNotContain("[y/N]", terminal.ToString());
            Assert.Null(Receipt(f));
        }
        finally
        {
            release.TrySetResult(new("assistant", "done"));
            await turn;
        }
        Assert.Single(f.Requests);
    }

    [Fact]
    public async Task SnoozingAnEnabledProfileDoesNotTurnItOffOrRestartTheWindow()
    {
        using var f = new CliFixture();
        var enabled = await f.RunWith("y\n", true, "autoprune", "on");
        Assert.True(enabled.Code == 0, enabled.Error);
        var before = (await f.Ok("autoprune", "--json")).Json;
        var snooze = await f.RunWith("yes\n", true, "autoprune", "later");
        Assert.True(snooze.Code == 0, snooze.Error);
        Assert.Contains("does not suspend deletion", snooze.Error);
        var after = (await f.Ok("autoprune", "--json")).Json;
        Assert.True(after.GetProperty("enabled").GetBoolean());
        Assert.Equal(before.GetProperty("activatedAt").GetDateTimeOffset(), after.GetProperty("activatedAt").GetDateTimeOffset());
        Assert.True(after.TryGetProperty("snoozedUntil", out _));
        Assert.False(after.TryGetProperty("lastRun", out _));
    }
}
