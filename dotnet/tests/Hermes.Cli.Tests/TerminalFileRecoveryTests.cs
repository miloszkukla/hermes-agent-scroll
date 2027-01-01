using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalFileRecoveryTests
{
    private const string Hint = "Use file recovery directly in an idle private chat";
    private const string Marker = "unshared retained text";

    private static async Task<(string Chat, string Version)> Seed(CliFixture f)
    {
        File.WriteAllText(Path.Combine(f.Workspace, "note.md"), Marker + "\n2\n3\n4\n5\n6\nbefore\n");
        f.Answer = (request, _) => Task.FromResult(request.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "Done")
            : new ChatMessage("assistant", "", [new ToolCall("edit", "patch",
                """{"path":"note.md","old_string":"before","new_string":"after"}""")]));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateInteractiveChat(workspace: f.Workspace);
        await host.SendAsync(chat.Id, "patch", new(Approve: (_, _) => Task.FromResult(true)), cancellationToken: f.Token);
        var id = Assert.Single(host.FileHistory(chat.Id)).CheckpointId;
        var retained = await host.RetainVersionAsync(chat.Id, id, "note.md", (_, _) => Task.FromResult(true), f.Token);
        f.Requests.Clear();
        return (chat.Id, Assert.IsType<RetainedFileVersion>(retained).Id);
    }

    [Fact]
    public async Task PrivateTerminalCanReviewAndSaveWithFreshChoicesAfterRestart()
    {
        using var f = new CliFixture();
        var (chat, version) = await Seed(f);
        var run = await f.RunWith($"/retained\n/compare-retained {version}\n" +
            $"/save-retained {version} --as discarded.md\nn\n/save-retained {version} --as \"copy file.md\"\ny\n" +
            $"/forget-retained {version}\nn\n/retained\n/quit\n", true, "chat", "-r", chat);
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains(version, run.Out);
        Assert.DoesNotContain(Marker, run.Out);
        Assert.Contains(Marker, run.Error);
        Assert.Contains("+after", run.Error);
        Assert.Contains("Save declined", run.Out);
        Assert.Contains("Removal declined", run.Out);
        Assert.False(File.Exists(Path.Combine(f.Workspace, "discarded.md")));
        Assert.Contains(Marker, File.ReadAllText(Path.Combine(f.Workspace, "copy file.md")));
        Assert.Contains("after", File.ReadAllText(Path.Combine(f.Workspace, "note.md")));

        Directory.Move(f.Workspace, f.Workspace + "-old");
        var forget = await f.RunWith($"/retained\n/forget-retained {version}\ny\n/retained\n/quit\n", true, "chat", "-r", chat);
        Assert.True(forget.Code == 0, forget.Error);
        Assert.Contains("Forgot retained version", forget.Out);
        Assert.Contains("No retained file versions", forget.Out);
        Assert.DoesNotContain(Marker, forget.Out + forget.Error);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("--read-only")]
    [InlineData("--chat-only")]
    [InlineData("--yes")]
    public async Task LaunchLimitsPreventDisclosureOrAutomaticRecovery(string option)
    {
        using var f = new CliFixture();
        var (chat, version) = await Seed(f);
        var run = await f.RunWith($"/compare-retained {version}\n/save-retained {version} --as no.md\n" +
            $"/forget-retained {version}\n/exit\n", true, "chat", "-r", chat, option);
        Assert.DoesNotContain(Marker, run.Out + run.Error);
        Assert.DoesNotContain("Forget this retained version?", run.Error);
        Assert.False(File.Exists(Path.Combine(f.Workspace, "no.md")));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(version, Assert.Single(host.RetainedVersions(chat)).Id);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/retain-version")]
    [InlineData("/retained")]
    [InlineData("/compare-retained id")]
    [InlineData("/save-retained id --as result.md")]
    [InlineData("/forget-retained id")]
    [InlineData("/q /RETAINED")]
    [InlineData("/q edit 1 /save-retained")]
    [InlineData("/s /forget-retained")]
    public async Task CommandsNeverEnterUnattendedOrConnectedTurns(string command)
    {
        using var f = new CliFixture();
        Assert.True(TerminalEditor.IsPrivateCommand(command));
        foreach (var run in new[]
        {
            await f.Run("chat", "-z", command),
            await f.RunWith(command + "\n", false, "chat"),
            await f.RunWith(command + "\n", false, "batch"),
            await f.RunWith(command + "\n/quit\n", false, "chat", "--interactive"),
        })
        {
            Assert.DoesNotContain("Keep this earlier version", run.Error);
            Assert.DoesNotContain("No retained file versions", run.Out);
        }
        var remote = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: command + "\n/exit\n");
        Assert.Contains(Hint, remote.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task CommandsNeverReplayFromQueueSteeringOrPriorMessages()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateInteractiveChat(workspace: f.Workspace).Id;
        const string text = "/retain-version 12345678901234567890123456789012 file.md";
        host.Store.Append(chat, new("user", text));
        host.Store.EnqueueInput(chat, text, []);
        var run = await f.RunWith("/retry\n/q drain\n/q /retained\n/s /forget-retained\n/quit\n", true, "chat", "-r", chat);
        Assert.Equal(4, run.Error.Split(Hint).Length - 1);
        Assert.Equal(text, Assert.Single(host.Store.QueuedInputs(chat)).Text);
        Assert.Single(host.Store.Messages(chat));
        Assert.Empty(f.Requests);
    }
}
