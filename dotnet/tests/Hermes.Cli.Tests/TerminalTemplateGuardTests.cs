using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class TerminalTemplateGuardTests
{
    [Theory]
    [InlineData("/bp custom-reminder what=unattended")]
    [InlineData("  /BLUEPRINT    custom-reminder what=example")]
    [InlineData("/blueprint nonexistent-template")]
    [InlineData("/suggestions catalog")]
    [InlineData("/suggest CLEAR")]
    [InlineData("/suggestions from-chat")]
    [InlineData("/suggestions unknown")]
    [InlineData("/q add /suggest catalog")]
    [InlineData("/queue edit 2 /bp custom-reminder")]
    [InlineData("/s /suggestions accept 1")]
    public async Task PrivateControlsStayOutOfPipesHistoryAndBatchEvenWithYes(string line)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(line));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", line, "--yes"),
            await f.RunWith(line + "\n", false, "chat", "--yes"),
            await f.RunWith(line + "\n", false, "batch"),
        })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
        }
        var redirected = await f.RunWith(line + "\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.DoesNotContain("Allow once?", redirected.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Routines.Suggestions());
        Assert.Empty(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConnectedChatNeverReceivesLocalSchedulingCommands()
    {
        using var f = new CliFixture();
        var run = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"],
            _ => Task.CompletedTask, lines: "/bp custom-reminder\n/suggest catalog\n/q /blueprint\n/s /suggestions clear\n/quit\n");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(4, run.Error.Split("Type blueprint and suggestion commands").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Routines.Suggestions());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task APrivateQueueCannotAddEditOrDrainAStandaloneControl()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        string original = "/suggestions catalog";
        host.Store.EnqueueInput(chat.Id, original, []);
        var run = await f.RunWith("/q add /bp custom-reminder\n/q edit 1 /suggest clear\n/q drain\n/quit\n",
            true, "chat", "-r", chat.Id, "--yes");
        Assert.Equal(3, run.Error.Split("Type blueprint and suggestion commands").Length - 1);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Equal(original, Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Routines.Suggestions());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ExplicitlyReviewedComposerExampleAndInlineTextStayLiteral()
    {
        using var f = new CliFixture();
        using var input = new StringReader("/compose\ny\nExample of /bp custom-reminder\n/quit\n");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        const string example = "/suggestions catalog";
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
        Assert.Equal([example, "Example of /bp custom-reminder"], f.Requests.Select(r => r.Messages[^1].Content));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Routines.Suggestions());
    }

    [Fact]
    public async Task UnsupportedTemplatesAndDisabledToolsetsExplainWhySchedulingIsUnavailable()
    {
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { DisabledToolsets = Toolset.Routines });
        var run = await f.RunWith("/bp weekly-review\n/bp custom-reminder\n/suggest from-chat\n/quit\n",
            true, "chat", "--yes");
        Assert.Contains("Requires connected tasks", run.Error);
        Assert.Contains("Enable the routines toolset", run.Error);
        Assert.Contains("Complete a chat turn", run.Error);
        Assert.DoesNotContain("Allow once?", run.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Routines.List());
        Assert.Empty(host.Routines.Suggestions());
        Assert.Empty(f.Requests);
    }
}
