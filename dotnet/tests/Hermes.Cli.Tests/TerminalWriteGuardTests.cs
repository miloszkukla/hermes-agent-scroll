using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalWriteGuardTests
{
    [Theory]
    [InlineData("/memory approval on")]
    [InlineData("/skills approve all")]
    [InlineData("  /MEMORY   DEny 00001111222233334444555566667777")]
    [InlineData("/skills diff missing")]
    [InlineData("/skills pending extra words")]
    [InlineData("/memory drop all")]
    [InlineData("/memory apply")]
    [InlineData("/q add /memory pending")]
    [InlineData("/queue edit 2 /skills approve all")]
    [InlineData("/s /skills approval on")]
    public async Task PrivateReviewControlsAreNeverForwardedWithoutAConsole(string command)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", command, "--yes"),
            await f.RunWith(command + "\n", false, "chat", "--yes"),
            await f.RunWith(command + "\n", false, "batch"),
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("00001111222233334444555566667777", run.Out + run.Error);
        }
        var redirected = await f.RunWith(command + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("Allow once?", redirected.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.False(host.GetWriteMode("memory").Enabled);
        Assert.False(host.GetWriteMode("skills").Enabled);
        Assert.Empty(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/memory")]
    [InlineData("/memory user")]
    [InlineData("/skills")]
    [InlineData("/skills list")]
    [InlineData("/memory-book approval")]
    [InlineData("Explain how /skills pending works")]
    [InlineData("/memory approve-me")]
    [InlineData("/q Explain /skills pending")]
    [InlineData("/s review this ordinary message")]
    public void OtherOperationsAndInlineExamplesAreUnchanged(string line) =>
        Assert.False(CliApplication.IsWriteControl(line));

    [Fact]
    public async Task ExplicitlyReviewedComposerExampleStaysLiteralWithoutChangingTheSetting()
    {
        using var f = new CliFixture();
        using var input = new StringReader("/compose\ny\n/quit\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        const string example = "/memory approval on";
        var editor = new PromptComposer
        {
            Variable = _ => "fixture",
            Run = (start, _) =>
            {
                File.WriteAllText(Assert.Single(start.ArgumentList), example);
                return Task.FromResult(0);
            }
        };
        var app = new CliApplication(input, output, diagnostics, true, f.CreateProvider) { Composer = editor };
        Assert.Equal(0, await app.RunAsync(["--home", f.Root, "chat", "--yes"], f.Token));
        Assert.Contains("Send one message", diagnostics.ToString());
        Assert.Equal(example, Assert.Single(f.Requests).Messages[^1].Content);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.False(host.GetWriteMode("memory").Enabled);
    }

    [Fact]
    public async Task APrivateQueueCannotAddEditOrDrainAStandaloneControl()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        string original = "/memory approve all";
        host.Store.EnqueueInput(chat.Id, original, []);
        var result = await f.RunWith("/q add /memory pending\n/q edit 1 /skills reject all\n/q drain\n/quit\n",
            true, "chat", "-r", chat.Id, "--yes");
        Assert.Equal(3, result.Error.Split("Type memory and skill review commands").Length - 1);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Equal(original, Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task GatewayRefusesControlLookingPromptsBeforeReadingItsQueue()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"],
            _ => Task.CompletedTask, lines: "/memory approval on\n/skills drop all\n/q /memory pending\n/s /skills approval off\n/quit\n");
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(4, result.Error.Split("Type memory and skill review commands").Length - 1);
        Assert.DoesNotContain("Allow once?", result.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.False(host.GetWriteMode("memory").Enabled);
        Assert.False(host.GetWriteMode("skills").Enabled);
    }

    [Fact]
    public async Task BareMemoryAndSkillsRetainTheirContentsAndIntroduceTheReviewCommands()
    {
        using var f = new CliFixture();
        await f.Ok("memory", "add", "Current note");
        await f.Ok("memory", "add", "User note", "--target", "user");
        await f.Ok("skills", "create", "local-guide", "--description", "A guide", "Open the window.");
        var result = await f.RunWith("/memory\n/memory user\n/skills\n/help\n/quit\n", true, "chat");
        Assert.Contains("Current note", result.Out);
        Assert.Contains("User note", result.Out);
        Assert.Contains("local-guide", result.Out);
        Assert.Contains("/memory pending", result.Error);
        Assert.Contains("/skills pending", result.Error);
        Assert.Contains("approval [on|off|status]", result.Out);
        Assert.Empty(f.Requests);
    }
}
