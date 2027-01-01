using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalInitTests
{
    private const string Body = "## Build and test\n\nBuild the console project with dotnet build.";
    private const string Generated = "<!-- hermes:init:start -->\n" + Body + "\n<!-- hermes:init:end -->\n";

    private static void EnableInspection(CliFixture f)
    {
        File.WriteAllText(Path.Combine(f.Workspace, "build.md"), "Use dotnet build here.");
        f.Answer = (request, _) => Task.FromResult(request.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", Body)
            : new ChatMessage("assistant", "", [new("inspect", "read_file", """{"path":"build.md"}""")]));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task WorkspaceInspectionAndTheExactFileRequireSeparateApproval(bool existing, bool save)
    {
        using var f = new CliFixture();
        string file = Path.Combine(f.Workspace, "AGENTS.md");
        const string human = "Keep the original maintainer notes.\n";
        if (existing) File.WriteAllText(file, human);
        string expected = (existing ? human + "\n" : "") + Generated;
        EnableInspection(f);
        string choice = save ? "yes" : "no";
        var run = await f.RunWith($"/init Verify the build\nyes\n{choice}\n/quit\n",
            true, "chat", "--workspace", f.Workspace, "--model", "chosen", "--yes");
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(2, f.Requests.Count);
        var request = f.Requests[0];
        Assert.Equal("chosen", request.Options.Model);
        Assert.Contains("Verify the build", request.Messages[1].Content);
        Assert.DoesNotContain("profile-private", request.Messages[1].Content);
        Assert.Contains(f.Requests[1].Messages, row => row.Role == "tool" && row.Content.Contains("Use dotnet build here."));
        Assert.Equal(["read_file", "search_files"], request.Tools.Select(tool => tool.Name).Order());
        string[] stages = run.Error.Split("Allow once?");
        Assert.Equal(3, stages.Length);
        Assert.Contains("inspect_project", stages[0]);
        Assert.Contains("Verify the build", stages[0]);
        Assert.Contains(file, stages[0]);
        if (existing)
        {
            Assert.Contains(human, stages[0]);
            Assert.Contains(human.TrimEnd(), request.Messages[1].Content);
        }
        Assert.Contains("save_instructions", stages[1]);
        Assert.Contains("Changes to AGENTS.md", stages[1]);
        Assert.Contains("Complete AGENTS.md\n\n" + expected, stages[1]);
        if (save)
        {
            Assert.Equal(expected, File.ReadAllText(file));
            Assert.Contains((existing ? "Updated   " : "Created   ") + file, run.Out);
            Assert.Contains("Start a new chat in this project", run.Out);
        }
        else
        {
            Assert.Contains("No file was saved", run.Error);
            Assert.DoesNotContain("Start a new chat", run.Out);
            Assert.Contains(expected.TrimEnd(), run.Out);
            if (existing) Assert.Equal(human, File.ReadAllText(file));
            else Assert.False(File.Exists(file));
        }
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var session = Assert.Single(host.Store.List());
        Assert.Empty(host.Store.Messages(session.Id));
    }

    [Fact]
    public async Task DecliningInspectionWithYesFlagSendsNothingAndLeavesHumanNotesAlone()
    {
        using var f = new CliFixture();
        string file = Path.Combine(f.Workspace, "AGENTS.md");
        File.WriteAllText(file, "Preserve the examples.");
        var run = await f.RunWith("/init\nno\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Preserve the examples.", run.Error);
        Assert.Contains("Project inspection declined", run.Out);
        Assert.DoesNotContain("save_instructions", run.Error);
        Assert.Empty(f.Requests);
        Assert.Equal("Preserve the examples.", File.ReadAllText(file));
    }

    [Fact]
    public async Task ReadOnlyAndUnchangedFilesDoNotPromptToWrite()
    {
        using var f = new CliFixture();
        EnableInspection(f);
        var preview = await f.RunWith("/init\nyes\n/quit\n", true, "chat", "--read-only");
        Assert.Contains("inspect_project", preview.Error);
        Assert.DoesNotContain("save_instructions", preview.Error);
        Assert.Contains(Generated.TrimEnd(), preview.Out);
        string file = Path.Combine(f.Workspace, "AGENTS.md");
        Assert.False(File.Exists(file));
        File.WriteAllText(file, Generated);
        var unchanged = await f.RunWith("/init\nyes\n/quit\n", true, "chat");
        Assert.Contains("AGENTS.md is unchanged.", unchanged.Out);
        Assert.DoesNotContain("save_instructions", unchanged.Error);
        Assert.Equal(Generated, File.ReadAllText(file));
    }

    [Fact]
    public async Task UnverifiedAdviceCannotBecomeProjectInstructions()
    {
        using var f = new CliFixture();
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", Body));
        var result = await f.RunWith("/init\nyes\n/quit\n", true, "chat", "--yes");
        Assert.Contains("did not complete a project inspection", result.Error);
        Assert.DoesNotContain("save_instructions", result.Error);
        Assert.False(File.Exists(Path.Combine(f.Workspace, "AGENTS.md")));
    }

    [Fact]
    public async Task RemoteAndRedirectedInputCannotStartInspectionAndPendingWorkStaysPut()
    {
        using var f = new CliFixture();
        var script = await f.RunWith("/init notes\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.Contains("interactive private local", script.Error);
        var remote = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/init notes\n/quit\n");
        Assert.Contains("private local project chat", remote.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.EnqueueInput(chat.Id, "Preserved input", []);
        var held = await f.RunWith("/init notes\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.Contains("pending queue", held.Error);
        Assert.Equal("Preserved input", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        var reference = await f.RunWith("/init @file:AGENTS.md\n/quit\n", true, "chat");
        Assert.Contains("plain-text task", reference.Error);
        Assert.Empty(f.Requests);
    }
}
