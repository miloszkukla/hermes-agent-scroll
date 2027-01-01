using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalToolProgressTests
{
    private static void RepeatedTools(CliFixture f)
    {
        File.WriteAllText(Path.Combine(f.Workspace, "private-file.md"), "private-output");
        f.Answer = (request, _) => Task.FromResult(request.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Finished")
            : new ChatMessage("assistant", "Planning steps",
            [
                new("one", "read_file", """{"path":"private-file.md"}"""),
                new("two", "read_file", """{"path":"missing.md"}"""),
                new("three", "search_files", """{"pattern":"needle"}"""),
                new("four", "read_file", """{"path":"absent.md"}""")
            ]));
    }

    [Theory]
    [InlineData("", 4)]
    [InlineData("/verbose all\n", 4)]
    [InlineData("/verbose new\n", 3)]
    [InlineData("/verbose off\n", 0)]
    [InlineData("/verbose verbose\n", 4)]
    public async Task ProgressIsDisplayOnlyAndNeverIncludesTheToolPayload(string prefix, int count)
    {
        using var f = new CliFixture();
        RepeatedTools(f);
        var result = await f.RunWith(prefix + "Explore\n/quit\n", true, "chat", "-v");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Finished", result.Out);
        Assert.Equal(count != 0, result.Out.Contains("Planning steps"));
        Assert.Equal(count, result.Error.Split("↳ ").Length - 1);
        Assert.Contains("26 in • 10 out", result.Error);
        Assert.DoesNotContain("private-file", result.Error + result.Out);
        Assert.DoesNotContain("private-output", result.Error + result.Out);
        Assert.DoesNotContain("needle", result.Error + result.Out);
        Assert.DoesNotContain("provider-private", result.Error + result.Out);
        if (prefix == "/verbose verbose\n")
        {
            Assert.Contains("↳ read_file · completed · ", result.Error);
            Assert.Contains("↳ read_file · error · ", result.Error);
        }
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal(4, f.Requests.Last().Messages.Count(m => m.Role == "tool"));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = Assert.Single(host.Store.List());
        var messages = host.Store.Messages(chat.Id);
        Assert.Equal(4, messages.Count(row => row.Role == "tool"));
        Assert.Contains(messages, row => row.Role == "tool" && row.Content.Contains("private-output"));
        Assert.Equal(26, chat.InputTokens);
        Assert.Equal(10, chat.OutputTokens);
    }

    [Theory]
    [InlineData("all", 4)]
    [InlineData("new", 3)]
    [InlineData("off", 0)]
    [InlineData("verbose", 4)]
    public async Task FocusRestoresTheLevelAndCountsOnlyLinesHiddenThisTurn(string mode, int count)
    {
        using var f = new CliFixture();
        RepeatedTools(f);
        var result = await f.RunWith($"/verbose {mode}\n/verbose focus\n/verbose focus status\nFirst\n/verbose focus off\nSecond\n/quit\n",
            true, "chat");
        Assert.Contains("Focus on", result.Out);
        Assert.Contains("[focus] you", result.Error);
        Assert.Equal(count, result.Error.Split("↳ ").Length - 1);
        if (count > 0) Assert.Contains($"{count} tool lines hidden", result.Error);
        else Assert.DoesNotContain("tool lines hidden", result.Error);
        Assert.Equal(2, result.Out.Split("Finished").Length - 1);
        Assert.False(DisplayPreferences.Read(f.Profile).FocusView);
    }

    [Fact]
    public async Task FocusPersistsOnlyInPrivateInteractiveChatsAndNeverChangesStructuredEvents()
    {
        using var f = new CliFixture();
        RepeatedTools(f);
        var set = await f.RunWith("/verbose new\n/verbose focus on\n/quit\n", true, "chat");
        Assert.Contains("restores new", set.Out);
        Assert.True(DisplayPreferences.Read(f.Profile).FocusView);
        var events = await f.Ok("-z", "Explore", "--format", "stream-json");
        Assert.Equal(4, events.Lines.Count(e => e.GetProperty("type").GetString() == "tool_use"));
        Assert.Equal(4, events.Lines.Count(e => e.GetProperty("type").GetString() == "tool_result"));
        Assert.Empty(events.Error);
        var restored = await f.RunWith("/verbose focus status\n/verbose\n/quit\n", true, "chat");
        Assert.Contains("restores all", restored.Out);
        Assert.Contains("Tool progress NEW", restored.Out);
        Assert.False(DisplayPreferences.Read(f.Profile).FocusView);
        Assert.DoesNotContain(" in • ", restored.Error);
    }

    [Fact]
    public async Task SuppressionNeverAnswersOrSuppressesAnApproval()
    {
        using var f = new CliFixture();
        f.Answer = (r, _) => Task.FromResult(r.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Ready")
            : new ChatMessage("assistant", "", [new("edit", "write_file", """{"path":"new.md","content":"test"}""")]));
        var result = await f.RunWith("/verbose focus on\nEdit\nn\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Allow once?", result.Error);
        Assert.Contains("1 tool line hidden", result.Error);
        Assert.False(File.Exists(Path.Combine(f.Workspace, "new.md")));
        Assert.True(f.Requests.Last().Messages.Last(m => m.Role == "tool").IsError);
    }

    [Fact]
    public async Task InvalidRetiredPipedAndQueuedInputsNeverChangeTheLevelOrSend()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("/verbose log\n/focus\n/verbose focus yes extra\n/q /verbose off\n/quit\n", true, "chat");
        Assert.Contains("Use /verbose [off", result.Error);
        Assert.Contains("instead of /focus", result.Error);
        Assert.Contains("Use /verbose directly", result.Error);
        Assert.NotEqual(0, (await f.Run("chat", "-z", "/verbose verbose")).Code);
        Assert.NotEqual(0, (await f.RunWith("/verbose focus\n", false, "batch")).Code);
        Assert.Empty(f.Requests);
        Assert.False(DisplayPreferences.Read(f.Profile).FocusView);
    }

    [Fact]
    public async Task ConnectedViewCannotApplyOrRoutePrivateProgressControls()
    {
        using var f = new CliFixture();
        var result = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/verbose\n/verbose focus\n/q /verbose all\n/steer /verbose off\n/exit\n");
        Assert.Equal(4, result.Error.Split("Use /verbose directly").Length - 1);
        Assert.False(DisplayPreferences.Read(f.Profile).FocusView);
        Assert.Empty(f.Requests);
    }
}
