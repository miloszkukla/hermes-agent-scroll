using Hermes.Application;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class TerminalQueueTests
{
    private static ChatMessage LastUser(ProviderRequest request) => request.Messages.Last(row => row.Role == "user");

    [Fact]
    public async Task IdleQueueSendsLiteralPromptsAndStopOrSteerNeverBecomeFreshTurns()
    {
        using var f = new CliFixture();
        var result = await f.RunWith("/q\n/s never\n/steer never\n/stop\n/stop extra\n/q add /quit\n/queue list files\n/q add clear\n/exit\n",
            true, "chat");
        Assert.Equal(0, result.Code);
        Assert.Contains("No queued messages", result.Error);
        Assert.Equal(3, result.Error.Split("no active turn").Length - 1);
        Assert.Contains("without arguments", result.Error);
        Assert.Equal(["/quit", "list files", "clear"], f.Requests.Select(r => LastUser(r).Content));
    }

    [Fact]
    public async Task LiteralArgumentsAndPipedPromptsCannotOperateTheQueue()
    {
        using var f = new CliFixture();
        await f.Ok("chat", "-z", "/q clear");
        var result = await f.RunWith("/stop\n", false, "chat");
        Assert.Equal(0, result.Code);
        Assert.Equal(["/q clear", "/stop"], f.Requests.Select(r => LastUser(r).Content.Trim()));
        var scripted = await f.RunWith("/q do not send\n/s do not send\n/stop\n/quit\n", false, "chat", "--interactive");
        Assert.Contains("interactive private local chat", scripted.Error);
        Assert.Equal(2, f.Requests.Count);
    }

    [Fact]
    public async Task QueueReviewRespectsPendingDraftAndFilesAndReopensTheExactReference()
    {
        using var f = new CliFixture();
        File.WriteAllText(Path.Combine(f.Workspace, "selected.md"), "frozen excerpt");
        var staged = Path.Combine(f.Workspace, "attachment.md");
        File.WriteAllText(staged, "attachment");
        var result = await f.RunWith($"/attach {staged}\n/q @file:selected.md\nn\n/q another\n/draft\ny\n/quit\n",
            true, "chat", "--yes");
        Assert.Equal(0, result.Code);
        Assert.Contains("Use /draft", result.Error);
        Assert.Equal(2, result.Error.Split("Allow once?").Length - 1);
        var user = LastUser(Assert.Single(f.Requests));
        Assert.Equal("@file:selected.md", AttachedContext.Original(user.Content));
        Assert.Contains("frozen excerpt", user.Content);
        Assert.Equal("attachment.md", Assert.Single(user.Attachments!).Name);
    }

    [Fact]
    public async Task OrderAndAttachmentsSurviveEditsAndExplicitDrainSendsOnlyReviewedPayloads()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateChat(workspace: f.Workspace).Id;
        host.Store.EnqueueInput(id, "first", []);
        var initial = host.Store.EnqueueInput(id, "second", [new("example.md", "text/plain", "ZmlsZSBjb250ZW50")]);
        var edit = await f.RunWith("/q\n/queue edit 2 /quit\n/q move 2 1\n/q third\n/q rm 2\n/q hold\n/q drain\nn\n/quit\n",
            true, "chat", "-r", id, "--yes");
        Assert.Equal(0, edit.Code);
        Assert.Empty(f.Requests);
        var held = host.Store.QueuedInputs(id);
        Assert.Equal(["/quit", "third"], held.Select(row => row.Text));
        Assert.NotEqual(initial.Id, held[0].Id);
        Assert.Equal("example.md", Assert.Single(held[0].FileNames));
        Assert.Contains("file content", edit.Error);
        Assert.Contains("queue_drain", edit.Error);
        Assert.Contains(f.Workspace, edit.Error);
        Assert.Contains("stored-model", edit.Error);
        Assert.Contains("localhost:11434", edit.Error);
        var run = await f.RunWith("/q drain\ny\n/q\n/quit\n", true, "chat", "-r", id);
        Assert.True(run.Code == 0, run.Error);
        Assert.Equal(["/quit", "third"], f.Requests.Select(r => LastUser(r).Content));
        Assert.Equal("ZmlsZSBjb250ZW50", Assert.Single(LastUser(f.Requests[0]).Attachments!).DataBase64);
        Assert.Empty(host.Store.QueuedInputs(id));
        Assert.Contains("No queued messages", run.Error);
    }

    [Fact]
    public async Task EditingRequiresTheDisplayedPositionsAndClearingRequiresSeparateConsent()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateChat().Id;
        host.Store.EnqueueInput(id, "one", []);
        host.Store.EnqueueInput(id, "two", []);
        var result = await f.RunWith("/q rm 1\n/q move 2 8\n/q clear\nn\n/quit\n", true, "chat", "-r", id, "--yes");
        Assert.Contains("Review these positions", result.Error);
        Assert.Contains("Choose a position", result.Error);
        Assert.Contains("queue_clear", result.Error);
        Assert.Equal(["one", "two"], host.Store.QueuedInputs(id).Select(row => row.Text));
        await f.RunWith("/q clear\ny\n/exit\n", true, "chat", "-r", id);
        Assert.Empty(host.Store.QueuedInputs(id));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingTheTailOrFailingMidDrainLeavesTheEntireRemainingOrderOnHold(bool edit)
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateChat().Id;
        foreach (var text in new[] { "one", "two", "three" }) host.Store.EnqueueInput(id, text, []);
        f.Answer = (_, _) =>
        {
            if (!edit) throw new InvalidOperationException("Provider stopped");
            var queue = host.Store.QueuedInputs(id);
            host.Store.EditQueuedInput(id, queue.Last().Id, "unreviewed");
            return Task.FromResult(new ChatMessage("assistant", "ok"));
        };
        var result = await f.RunWith("/q drain\ny\n/q\n/quit\n", true, "chat", "-r", id);
        Assert.Equal("one", LastUser(Assert.Single(f.Requests)).Content);
        Assert.Equal(["two", edit ? "unreviewed" : "three"], host.Store.QueuedInputs(id).Select(row => row.Text));
        Assert.Contains("Held in this chat", result.Error);
    }

    [Fact]
    public async Task PausedQueueCanBeChangedButReviewDoesNotAllowImplicitResume()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateChat().Id;
        host.Store.EnqueueInput(id, "earlier", []);
        var result = await f.RunWith("/pause wait\n/q later\n/q drain\n/pause off\n/q\n/exit\n", true, "chat", "-r", id);
        Assert.Contains("paused", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
        Assert.Equal(["earlier", "later"], host.Store.QueuedInputs(id).Select(row => row.Text));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task FrozenReferencesInSavedRowsAreNeverReinterpretedOrReadAgain()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateChat(workspace: f.Workspace).Id;
        host.Store.EnqueueInput(id, "earlier", []);
        string path = Path.Combine(f.Workspace, "saved.md");
        File.WriteAllText(path, "old selected text");
        var add = await f.RunWith("/q @file:saved.md\ny\n/q\n/exit\n", true, "chat", "-r", id);
        Assert.Contains("[workspace snapshot]", add.Error);
        Assert.Empty(f.Requests);
        File.WriteAllText(path, "do not replace");
        var run = await f.RunWith("/q drain\ny\n/exit\n", true, "chat", "-r", id);
        Assert.Contains("old selected text", run.Error);
        Assert.DoesNotContain("do not replace", run.Error);
        Assert.Equal(2, f.Requests.Count);
        Assert.Contains("old selected text", LastUser(f.Requests[1]).Content);
    }

    [Fact]
    public async Task OversizedOrUnsupportedFilesNeverReceiveATerminalDrainApproval()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = host.CreateChat(workspace: f.Workspace).Id;
        var data = new byte[Attachments.MaxTextBytes + 1];
        host.Store.EnqueueInput(id, "held", [new("oversize.md", "text/plain", Convert.ToBase64String(data))]);
        var review = await f.RunWith("/q drain\n/exit\n", true, "chat", "-r", id);
        Assert.Contains("cannot review", review.Error);
        Assert.DoesNotContain("Allow once?", review.Error);
        Assert.Single(host.Store.QueuedInputs(id));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SensitiveRowsAreNotPrintedOrApprovedByABlindConfirmation()
    {
        using var f = new CliFixture();
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var id = host.CreateChat().Id;
        host.Store.EnqueueInput(id, "password=secret-example", []);
        var run = await f.RunWith("/q\n/q drain\n/exit\n", true, "chat", "-r", id);
        Assert.Contains("sensitive text", run.Error);
        Assert.DoesNotContain("secret-example", run.Error + run.Out);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.Single(host.Store.QueuedInputs(id));
        Assert.Empty(f.Requests);
    }
}
