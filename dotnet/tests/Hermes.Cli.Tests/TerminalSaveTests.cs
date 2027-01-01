using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Context;

namespace Hermes.Cli.Tests;

public sealed class TerminalSaveTests
{
    [Theory]
    [InlineData("snapshot", "json")]
    [InlineData("md", "md")]
    [InlineData("markdown", "markdown")]
    [InlineData("html", "html")]
    public async Task OnlyTheExactReviewedTranscriptIsWritten(string format, string extension)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        string file = Path.Combine(f.Workspace, $"meeting notes.{extension}");
        host.Store.Append(chat.Id, new("system", "Private prompt"));
        host.Store.Append(chat.Id, new("user", "First question" + AttachedContext.Marker + "Expanded file details",
            Attachments: [new("Private name", "text/plain", "cHJpdmF0ZQ==")]));
        host.Store.Append(chat.Id, new("assistant", "Answer\npassword=private-raw", Reasoning: "Hidden rationale"));
        host.Store.EnqueueInput(chat.Id, "Waiting prompt", []);
        var before = host.Store.Messages(chat.Id);
        var result = await f.RunWith($"/save {format} \"{file}\" --redact\nyes\n/quit\n",
            true, "chat", "-r", chat.Id, "--yes");
        Assert.True(result.Code == 0, result.Error);
        Assert.True(File.Exists(file), result.Error);
        string saved = File.ReadAllText(file);
        Assert.Contains("save_transcript", result.Error);
        Assert.Contains("Allow once?", result.Error);
        Assert.Contains(file, result.Error);
        Assert.Contains($"{Encoding.UTF8.GetByteCount(saved)} UTF-8 bytes", result.Error);
        Assert.Contains("--- File preview ---\n" + saved + "\n--- End of file preview ---", result.Error);
        Assert.Contains("Saved transcript   " + file, result.Out);
        Assert.Contains("First question", saved);
        Assert.Contains("Answer", saved);
        Assert.Contains("Omitted 1 attachment", saved);
        foreach (var hidden in new[] { "Private prompt", "Expanded file details", "Private name", "private-raw",
                     "Hidden rationale", "Waiting prompt" })
            Assert.DoesNotContain(hidden, result.Error + saved);
        if (extension == "json")
            Assert.Equal(2, JsonSerializer.Deserialize<JsonElement>(saved).GetProperty("message_count").GetInt32());
        if (extension == "html")
            Assert.Contains("Content-Security-Policy", saved);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(host.Store.Messages(chat.Id)));
        Assert.Equal("Waiting prompt", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task BareUsageAndRefusalWithYesFlagDoNotWriteOrConsumeAStagedFile()
    {
        using var f = new CliFixture();
        string file = Path.Combine(f.Workspace, "pending.md");
        File.WriteAllText(file, "Pending file");
        var result = await f.RunWith($"/save\nFirst\n/attach {file}\n/save md\nn\nSecond\n/quit\n", true, "chat", "--yes");
        Assert.Contains("/save <json|md|html>", result.Out);
        Assert.Contains("Save declined", result.Error);
        Assert.DoesNotContain("Pending file", result.Error);
        Assert.Empty(Directory.GetFiles(f.Profile.Home, "hermes_conversation_*", SearchOption.AllDirectories));
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("pending.md", Assert.Single(f.Requests[1].Messages.Last(m => m.Role == "user").Attachments!).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewDestinationOrConversationChangeInvalidatesApproval(bool destination)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.Append(chat.Id, new("user", "User question"));
        string path = Path.Combine(f.Workspace, "notes.md");
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat", "-r", chat.Id], f.Token);
        terminal.Send($"/save md \"{path}\"");
        await terminal.ExpectAsync("Allow once?");
        if (destination) File.WriteAllText(path, "Someone else's work");
        else host.Store.Append(chat.Id, new("assistant", "Answer added by another client"));
        terminal.Send("yes", "/quit");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        if (destination) Assert.Equal("Someone else's work", File.ReadAllText(path));
        else Assert.False(File.Exists(path));
        Assert.DoesNotContain("Saved transcript", output.ToString());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConnectedAndRedirectedChatsCannotStartAReviewedExport()
    {
        using var f = new CliFixture();
        var script = await f.RunWith("/save md\n/quit\n", false, "chat", "--interactive", "--yes");
        var remote = await GatewayTerminalFixture.Run(f, ["gateway", "chat", "-r", "chat"], _ => Task.CompletedTask,
            lines: "/save JSON\n/quit\n");
        Assert.Contains("interactive private local chat", script.Error);
        Assert.Contains("No gateway transcript was exported", remote.Error);
        Assert.DoesNotContain("Allow once?", script.Error + remote.Error);
        Assert.Empty(f.Requests);
    }
}
