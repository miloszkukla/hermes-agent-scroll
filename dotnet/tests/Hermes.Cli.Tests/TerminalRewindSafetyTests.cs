using Hermes.Application;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalRewindTests
{
    [Fact]
    public async Task EarlierFilesStayOnTheOriginalAndStagedItemsSurviveADeclinedEdit()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A guide", "Pending instructions.");
        string old = Path.Combine(f.Workspace, "old.md");
        string staged = Path.Combine(f.Workspace, "staged.md");
        File.WriteAllText(old, "Old file");
        File.WriteAllText(staged, "Pending file");
        var result = await f.RunWith($"/attach {old}\nBefore\n/attach {staged}\n/skill guide\n" +
            "/rewind 1\nFirst change\nn\nSecond change\ny\n/quit\n", true, "chat", "--yes");
        Assert.Contains("earlier attachment", result.Error);
        Assert.Contains("staged.md", result.Error);
        Assert.Contains("staged skill instructions", result.Error);
        Assert.Contains("Not sent", result.Error);
        Assert.Equal(2, result.Error.Split("Allow once?").Length - 1);
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("old.md", Assert.Single(f.Requests[0].Messages[^1].Attachments!).Name);
        var final = f.Requests[1].Messages[^1];
        Assert.Equal("staged.md", Assert.Single(final.Attachments!).Name);
        Assert.Contains("Pending instructions.", final.Content);
        Assert.Contains("Second change", final.Content);
        Assert.DoesNotContain("First change", final.Content);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal(2, host.Store.List().Count);
    }

    [Theory]
    [InlineData("/undo")]
    [InlineData("/rewind 1")]
    public async Task AnEmptyEditNeverSendsOrConsumesPendingFiles(string command)
    {
        using var f = new CliFixture();
        string id = Seed(f, "Before");
        string staged = Path.Combine(f.Workspace, "pending.md");
        File.WriteAllText(staged, "Pending content");
        var result = await f.RunWith($"/attach {staged}\n{command}\n\nNew message\n/quit\n", true, "chat", "-r", id);
        Assert.Contains("Edit cancelled", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        var sent = Assert.Single(f.Requests).Messages[^1];
        Assert.Equal("New message", sent.Content);
        Assert.Equal("pending.md", Assert.Single(sent.Attachments!).Name);
    }

    [Theory]
    [InlineData("n", false)]
    [InlineData("y", true)]
    public async Task WorkspaceEditsReviewCurrentFilesBeforeBranching(string answer, bool sends)
    {
        using var f = new CliFixture();
        const string question = "Inspect @file:guide.md";
        const string original = question + AttachedContext.Marker + "old frozen copy";
        string id = Seed(f, original, "Later question");
        File.WriteAllText(Path.Combine(f.Workspace, "guide.md"), "current copy");
        var result = await f.RunWith($"/rewind 1\n{question}\n{answer}\n/quit\n", true, "chat", "-r", id, "--yes");
        Assert.Contains("Unsent draft\n  │ " + question, result.Error);
        Assert.DoesNotContain("old frozen copy", result.Error);
        Assert.Contains("current copy", result.Error);
        Assert.Contains("Allow once?", result.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Equal([original, "Later question"], Prompts(host, id));
        if (!sends)
        {
            Assert.Empty(f.Requests);
            Assert.Single(host.Store.List());
            Assert.Contains("edit remains open", result.Error);
            return;
        }

        string message = Assert.Single(f.Requests).Messages[^1].Content;
        Assert.Contains(message, result.Error);
        Assert.Contains("current copy", message);
        Assert.DoesNotContain("old frozen copy", message);
        var child = Assert.Single(host.Store.List(), row => row.ParentId == id);
        Assert.Equal(message, Assert.Single(Prompts(host, child.Id)));
        Assert.True(string.IsNullOrEmpty(child.Draft));
    }

    [Theory]
    [InlineData("/rewind 1", "Unsaved change")]
    [InlineData("/rewind", "1")]
    public async Task SelectionChangesDuringReviewNeverBranchOrSendOnTheSource(string command, string submission)
    {
        using var f = new CliFixture();
        string id = Seed(f, "Before", "Next");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        using var reader = new ChangingInput(command, submission, () => host.Store.Append(id, new("user", "Concurrent turn")));
        using var output = new StringWriter();
        using var log = new StringWriter();
        int code = await f.App(reader, output, log, true).RunAsync(["--home", f.Root, "chat", "-r", id], f.Token);
        Assert.Equal(0, code);
        Assert.Contains("chat changed", log.ToString());
        Assert.Empty(f.Requests);
        Assert.Single(host.Store.List());
        Assert.Equal(["Before", "Next", "Concurrent turn"], Prompts(host, id));
    }

    private sealed class ChangingInput(string command, string submission, Action change) : TextReader
    {
        private int _step;
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_step == 2) change();
            return ValueTask.FromResult<string?>(_step switch { 1 => command, 2 => submission, 3 => "/quit", _ => null });
        }
    }

    [Theory]
    [InlineData("api_key=synthetic-secret-value")]
    [InlineData("concealed\u001b[0mtext")]
    [InlineData("concealed\u202etext")]
    [InlineData(null)]
    public async Task UnsafeOrOversizedTextDoesNotReachTheEditBuffer(string? text)
    {
        using var f = new CliFixture();
        text ??= new string('x', 16_385);
        string id = Seed(f, text);
        var result = await f.RunWith("/rewind 1\n\n/quit\n", true, "chat", "-r", id);
        Assert.Contains("Type a replacement", result.Error);
        Assert.DoesNotContain("Unsent draft", result.Error);
        Assert.DoesNotContain(text, result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ConversationUndoLeavesACompletedFileChangeOnDisk()
    {
        using var f = new CliFixture();
        f.Answer = (request, _) => Task.FromResult(request.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Saved.")
            : new ChatMessage("assistant", "", [new("edit", "write_file", """{"path":"sample.md","content":"new"}""")]));
        var response = await f.RunWith("edit\ny\n/undo\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Opened branch", response.Error);
        Assert.Equal("new", File.ReadAllText(Path.Combine(f.Workspace, "sample.md")));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var source = Assert.Single(host.Store.List(), row => row.ParentId == null);
        var child = Assert.Single(host.Store.List(), row => row.ParentId == source.Id);
        Assert.Contains(host.Store.Messages(source.Id), row => row.Role == "tool");
        Assert.DoesNotContain(host.Store.Messages(child.Id), row => row.Role is "tool" or "assistant" or "user");
    }
}
