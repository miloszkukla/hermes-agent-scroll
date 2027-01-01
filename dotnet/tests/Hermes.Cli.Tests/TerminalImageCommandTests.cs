using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalImageCommandTests
{
    private const string Refusal = "idle private chat";

    private static void Prepare(CliFixture f)
    {
        f.Profile.Save(f.Profile.Load() with { Vision = true });
        File.WriteAllBytes(Path.Combine(f.Workspace, "small card.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
    }

    [Theory]
    [InlineData("/image \"small card.png\"")]
    [InlineData("/IMAGE 'small card.png'")]
    [InlineData(@"/image small\ card.png")]
    public async Task PrivateImageCommandStagesOneFileUntilTheNextExplicitMessage(string command)
    {
        using var f = new CliFixture();
        Prepare(f);
        var stage = await f.RunWith(command + "\n/quit\n", true, "chat");
        Assert.True(stage.Code == 0, stage.Error);
        Assert.Contains("Staged image • small card.png", stage.Error);
        Assert.Contains("1 × 1", stage.Error);
        Assert.Contains("bytes • 1 attached", stage.Error);
        Assert.Empty(f.Requests);
        var sent = await f.RunWith(command + "\nreview it\nnext\n/quit\n", true, "chat");
        Assert.True(sent.Code == 0, sent.Error);
        Assert.Equal(2, f.Requests.Count);
        var first = f.Requests[0].Messages.Last(m => m.Role == "user");
        Assert.Equal("review it", first.Content);
        var file = Assert.Single(first.Attachments!);
        Assert.Equal("small card.png", file.Name);
        Assert.Equal("image/png", file.MediaType);
        Assert.Empty(f.Requests[1].Messages.Last(m => m.Role == "user").Attachments ?? []);
    }

    [Fact]
    public async Task ImageCommandRefusesUnselectedWorkspaceAndAutoApprovalEvenForValidFiles()
    {
        using var f = new CliFixture();
        Prepare(f);
        const string input = "/image 'small card.png'\n/quit\n";
        var auto = await f.RunWith(input, true, "chat", "--yes");
        f.Profile.Save(f.Profile.Load() with { Workspace = null });
        var none = await f.RunWith(input, true, "chat");
        foreach (var run in new[] { auto, none })
        {
            Assert.Contains(Refusal, run.Error);
            Assert.DoesNotContain("Staged image", run.Error);
        }
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ImageCommandFailureKeepsThePriorDraftAndDoesNotEchoTheUntrustedPath()
    {
        using var f = new CliFixture();
        Prepare(f);
        var input = "/image 'small card.png'\n/image ../private-marker.png\n/image 'small card.png' comment\ncaption\n/quit\n";
        var run = await f.RunWith(input, true, "chat");
        Assert.Contains("Use /image PATH", run.Error);
        Assert.DoesNotContain("private-marker", run.Error);
        var message = Assert.Single(f.Requests).Messages.Last(m => m.Role == "user");
        Assert.Equal("caption", message.Content);
        Assert.Equal("small card.png", Assert.Single(message.Attachments!).Name);
    }

    [Fact]
    public async Task ImageCommandHonorsExistingAttachmentLimitAndDetach()
    {
        using var f = new CliFixture();
        Prepare(f);
        string commands = string.Concat(Enumerable.Repeat("/image 'small card.png'\n", Attachments.Limit + 1));
        var run = await f.RunWith(commands + "/detach\nplain\n/quit\n", true, "chat");
        Assert.Equal(Attachments.Limit, run.Error.Split("Staged image").Length - 1);
        Assert.Contains("Attachment limit reached", run.Error);
        Assert.Empty(Assert.Single(f.Requests).Messages.Last(m => m.Role == "user").Attachments ?? []);
    }

    [Theory]
    [InlineData("/image 'small card.png'")]
    [InlineData("/q /image 'small card.png'")]
    [InlineData("/q edit 1 /IMAGE 'small card.png'")]
    [InlineData("/s /image 'small card.png'")]
    public async Task ImageCommandCannotBeDispatchedFromHistoryOrUnattendedInput(string command)
    {
        using var f = new CliFixture();
        Prepare(f);
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", command),
            await f.RunWith(command + "\n", false, "chat"),
            await f.RunWith(command + "\n", false, "batch"),
            await f.RunWith(command + "\n/quit\n", false, "chat", "--interactive"),
        })
            Assert.DoesNotContain("Staged image", run.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ImageCommandRejectsQueuedAndConnectedInputAndRetryOfRestoredCommand()
    {
        using var f = new CliFixture();
        Prepare(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.Sessions.New("Original", f.Workspace).Id;
        const string command = "/image 'small card.png'";
        host.Store.Append(id, new("user", command));
        host.Store.Append(id, new("assistant", "Saved"));
        var local = await f.RunWith($"/q {command}\n/s {command}\n/retry\n/quit\n", true, "chat", "-r", id);
        Assert.Equal(3, local.Error.Split(Refusal).Length - 1);
        Assert.DoesNotContain("Staged image", local.Error);
        Assert.Empty(host.Store.QueuedInputs(id));
        Assert.Equal(2, host.Store.Messages(id).Count);
        var connected = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: $"{command}\n/q {command}\n/steer {command}\n/exit\n");
        Assert.True(connected.Code == 0, connected.Error);
        Assert.Equal(3, connected.Error.Split(Refusal).Length - 1);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ImageCommandInAnExistingQueueIsHeldWhenDraining()
    {
        using var f = new CliFixture();
        Prepare(f);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateInteractiveChat(workspace: f.Workspace).Id;
        const string command = "/image 'small card.png'";
        host.Store.EnqueueInput(id, command, []);
        var run = await f.RunWith("/q drain\n/quit\n", true, "chat", "-r", id);
        Assert.Contains(Refusal, run.Error);
        Assert.DoesNotContain("Staged image", run.Error);
        Assert.Equal(command, Assert.Single(host.Store.QueuedInputs(id)).Text);
        Assert.Empty(host.Store.Messages(id));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public void ImageCommandIsListedOnlyOnThePrivateTerminal()
    {
        Assert.Contains(TerminalCatalog.BuiltIns(TerminalSurface.Private), row => row.Name == "/image");
        Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Local), row => row.Name == "/image");
        Assert.DoesNotContain(TerminalCatalog.BuiltIns(TerminalSurface.Connected), row => row.Name == "/image");
    }
}
