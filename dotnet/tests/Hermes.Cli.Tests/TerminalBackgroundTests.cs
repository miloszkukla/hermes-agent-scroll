using System.Text.RegularExpressions;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class TerminalBackgroundTests
{
    private static async Task<string> AcceptedAsync(TerminalDialogue terminal, string label)
    {
        string log = await terminal.ExpectAsync(" accepted.");
        var match = Regex.Match(log, label + " ([0-9a-f]{32}) accepted\\.");
        Assert.True(match.Success, log);
        return match.Groups[1].Value;
    }

    [Fact]
    public async Task PrivateTaskAndReviewHaveDistinctApprovalsReceiptsAndNoForegroundEffects()
    {
        using var f = new CliFixture();
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = host.CreateChat(workspace: f.Workspace);
        host.Store.Append(chat.Id, new("user", "Reviewable history"));
        host.Store.Append(chat.Id, new("assistant", "Saved answer", Reasoning: "provider-private"));
        var held = host.Store.EnqueueInput(chat.Id, "Preserved input", []);
        var before = host.Store.Messages(chat.Id);
        f.Answer = (request, _) => Task.FromResult(new ChatMessage("assistant",
            request.Messages[^1].Content.Contains("Reviewable history") ? "Review finding" : "Job finding\npassword=private-raw"));
        var app = f.App(terminal.Input, output, terminal, true);
        var running = app.RunAsync(["--home", f.Root, "chat", "-r", chat.Id, "--model", "chosen", "--yes"], f.Token);
        terminal.Send("/background list tests in this project");
        string consent = await terminal.ExpectAsync("Allow once?");
        Assert.Contains("background — Start a background task?", consent);
        Assert.Contains("list tests in this project", consent);
        Assert.Contains("chosen", consent);
        Assert.DoesNotContain("Reviewable history", consent);
        Assert.Empty(f.Requests);
        terminal.Send("y");
        string taskId = await AcceptedAsync(terminal, "Background job");
        await terminal.ExpectAsync("Job finding");
        terminal.Send("/review Check the evidence");
        string reviewConsent = await terminal.ExpectAsync("Allow once?");
        Assert.Contains("review — Review the recent conversation?", reviewConsent);
        Assert.Contains("Reviewable history", reviewConsent);
        Assert.Contains("Saved answer", reviewConsent);
        Assert.Contains("Check the evidence", reviewConsent);
        Assert.DoesNotContain("Preserved input", reviewConsent);
        Assert.DoesNotContain("provider-private", reviewConsent);
        Assert.DoesNotContain("Job finding", reviewConsent);
        terminal.Send("yes");
        string reviewId = await AcceptedAsync(terminal, "Review");
        await terminal.ExpectAsync("Review finding");
        terminal.Send("/bg --list", "/bg --show " + taskId, "/bg --stop " + reviewId, "/quit");
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10), f.Token));
        Assert.DoesNotContain("private-raw", terminal.ToString());
        Assert.DoesNotContain("finding", output.ToString());
        Assert.Equal(2, terminal.ToString().Split("Job finding").Length - 1);
        Assert.Contains("no longer active", terminal.ToString());
        Assert.Equal(2, f.Requests.Count);
        Assert.Equal("list tests in this project", f.Requests[0].Messages[^1].Content);
        Assert.All(f.Requests, request =>
        {
            Assert.Equal("chosen", request.Options.Model);
            Assert.Equal(["read_file", "search_files"], request.Tools.Select(tool => tool.Name).Order());
            Assert.Equal(2, request.Messages.Count);
        });
        Assert.Equal(before, host.Store.Messages(chat.Id));
        Assert.Equal(held.Id, Assert.Single(host.Store.QueuedInputs(chat.Id)).Id);
        Assert.Equal(SideJobKind.Review, host.Store.SideJob(chat.Id, reviewId)!.Kind);
        Assert.Equal(SideJobKind.Background, host.Store.SideJob(chat.Id, taskId)!.Kind);
        var resumed = await f.RunWith($"/bg --list\n/bg --show {taskId}\n/quit\n", true, "chat", "-r", chat.Id);
        Assert.Contains("Job finding", resumed.Error);
        Assert.Contains(reviewId, resumed.Error);
        Assert.Contains("1 call   13 in · 5 out", resumed.Error);
        Assert.DoesNotContain("private-raw", resumed.Error);
    }

    [Fact]
    public async Task ExactStopCancelsOnlyTheRequestedJobAndNeverSendsWorkerPromptsToTheMainTurn()
    {
        using var f = new CliFixture();
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Answer = async (request, ct) =>
        {
            if (request.Messages[^1].Content == "Delayed task")
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new("assistant", "Independent result");
        };
        var running = f.App(terminal.Input, output, terminal, true)
            .RunAsync(["--home", f.Root, "chat", "--chat-only"], f.Token);
        terminal.Send("/bg Delayed task");
        Assert.Contains("No tools", await terminal.ExpectAsync("Allow once?"));
        terminal.Send("y");
        string id = await AcceptedAsync(terminal, "Background job");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), f.Token);
        terminal.Send("/bg --stop " + new string('a', 32), "/bg -- /quit", "y");
        await terminal.ExpectAsync("No matching background job");
        string other = await AcceptedAsync(terminal, "Background job");
        await terminal.ExpectAsync("Independent result");
        terminal.Send("/bg --stop " + id);
        await terminal.ExpectAsync("Stop requested for background job " + id);
        await terminal.ExpectAsync(id + "   cancelled");
        terminal.Send("/quit");
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10), f.Token));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var chat = Assert.Single(host.Store.List());
        Assert.Empty(host.Store.Messages(chat.Id));
        Assert.Equal(SideJobStatus.Cancelled, host.Store.SideJob(chat.Id, id)!.Status);
        Assert.Equal(SideJobStatus.Completed, host.Store.SideJob(chat.Id, other)!.Status);
        Assert.Equal(["Delayed task", "/quit"], f.Requests.Select(r => r.Messages[^1].Content));
        Assert.All(f.Requests, request => Assert.Empty(request.Tools));
    }

    [Fact]
    public async Task DeclineKeepsAttachmentsAndHeldDraftAndYesDoesNotAutoApprove()
    {
        using var f = new CliFixture();
        string file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending attachment");
        var result = await f.RunWith($"/attach {file}\n/bg First task\nno\nUser input\n" +
            "/pause\nHeld input\n/pause off\n/review\nn\n/draft\n/quit\n", true, "chat", "--yes");
        Assert.Equal(0, result.Code);
        Assert.Equal(2, result.Error.Split("Background job declined").Length - 1);
        Assert.Equal(2, f.Requests.Count);
        var first = f.Requests[0].Messages[^1];
        Assert.Equal("User input", first.Content);
        Assert.Equal("note.md", Assert.Single(first.Attachments!).Name);
        Assert.Equal("Held input", f.Requests[1].Messages[^1].Content);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.SideJobs(Assert.Single(host.Store.List()).Id));
    }

    [Fact]
    public async Task StartingWorkInAFreshChatDoesNotConsumeAnUnsentPromptFileOrSkill()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "guide", "--description", "A guide", "Pending skill details");
        string file = Path.Combine(f.Workspace, "note.md");
        File.WriteAllText(file, "Pending attachment");
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var running = f.App(terminal.Input, output, terminal, true)
            .RunAsync(["--home", f.Root, "chat", "--attach", file, "--skills", "guide"], f.Token);
        terminal.Send("/pause", "Preserve draft", "/pause off", "/bg Independent task", "y");
        await AcceptedAsync(terminal, "Background job");
        await terminal.ExpectAsync("Hello λ");
        terminal.Send("/draft", "/quit");
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10), f.Token));
        Assert.Equal(2, f.Requests.Count);
        var job = f.Requests[0].Messages[^1];
        Assert.Equal("Independent task", job.Content);
        Assert.Empty(job.Attachments ?? []);
        var main = f.Requests[1].Messages.Last(row => row.Role == "user");
        Assert.Contains("Pending skill details", main.Content);
        Assert.EndsWith("Preserve draft", main.Content);
        Assert.Equal("note.md", Assert.Single(main.Attachments!).Name);
    }

    [Fact]
    public async Task SwitchingChatsDetachesNoticesAndKeepsTheOriginalReceipt()
    {
        using var f = new CliFixture();
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        var answer = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Answer = (_, ct) => answer.Task.WaitAsync(ct);
        var running = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, "chat"], f.Token);
        terminal.Send("/bg Separate task", "yes");
        string id = await AcceptedAsync(terminal, "Background job");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var original = Assert.Single(host.Store.List());
        terminal.Send("/new", "/bg --list");
        await terminal.ExpectAsync("No background jobs");
        answer.SetResult(new("assistant", "Original chat only"));
        terminal.Send("/resume " + original.Id, "/bg --list");
        await terminal.ExpectAsync(id + "   ");
        terminal.Send("/quit");
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10), f.Token));
        Assert.DoesNotContain("Original chat only", terminal.ToString() + output);
        Assert.NotNull(host.Store.SideJob(original.Id, id));
    }

    [Fact]
    public async Task UnsupportedAndSensitivePromptsAreNeverDispatchedToAModel()
    {
        using var f = new CliFixture();
        var script = await f.RunWith("/bg task\n/review\n/quit\n", false, "chat", "--interactive", "--yes");
        Assert.Equal(2, script.Error.Split("interactive terminal").Length - 1);
        var rejected = await f.RunWith("/review\n/bg\n/bg --list\n/bg password=private-raw\n/bg @file:readme.md\n" +
            "/bg --stop\n/bg --unsafe\n/quit\n", true, "chat");
        Assert.Contains("resume a chat", rejected.Error);
        Assert.Contains("No background jobs", rejected.Error);
        Assert.Contains("Use /bg TEXT", rejected.Error);
        Assert.Contains("sensitive text", rejected.Error);
        Assert.Contains("text only", rejected.Error);
        Assert.DoesNotContain("private-raw", rejected.Error);
        Assert.DoesNotContain("Allow once?", rejected.Error);
        Assert.Empty(f.Requests);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Store.List());
    }

    [Theory]
    [InlineData("/bg list tests")]
    [InlineData("/review recent work")]
    [InlineData("/init")]
    public async Task CommandLineQueriesRemainLiteral(string prompt)
    {
        using var f = new CliFixture();
        await f.Ok("chat", "-q", prompt);
        Assert.Equal(prompt, Assert.Single(f.Requests).Messages.Last(row => row.Role == "user").Content);
    }

    [Theory]
    [InlineData("/bg this job", true)]
    [InlineData("/review", true)]
    [InlineData("  /BACKGROUND task", true)]
    [InlineData("/init", true)]
    [InlineData("/bgx task", false)]
    [InlineData("literal /bg", false)]
    public void PrivateControlsStayOutOfEditorHistory(string input, bool hidden) =>
        Assert.Equal(hidden, TerminalEditor.IsPrivateCommand(input));
}
