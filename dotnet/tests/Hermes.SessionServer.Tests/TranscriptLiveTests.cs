using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class TranscriptLiveTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARecentMountSeparatesThePartialFromDurableHistoryAndNewerEvents()
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            call.Delta("partial");
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "partial and final");
        };
        await api.StartAsync();
        await using var owner = await api.ConnectAsync();
        var events = new Events(owner);
        var id = (await owner.CreateAsync(cancellationToken: Token)).Id;
        api.Host.Store.AppendBatch(id, [new("user", "before"), new("assistant", "previous")]);
        var current = await owner.SubmitAsync(id, "now", "live", Token);
        await events.NextAsync("message.delta");
        await using var viewer = await api.ConnectAsync();
        var seen = new Events(viewer);
        var live = await viewer.ResumeRecentAsync(id, 1, Token);
        Assert.True(live.IsRunning);
        Assert.Equal("now", Assert.Single(live.Messages).Content);
        Assert.Equal("partial", live.PartialAssistant);
        Assert.Equal("live", live.SubmissionIds[live.Messages[0].Sequence]);
        Assert.Equal(current.AdmissionId, Assert.Single(live.Pending).AdmissionId);
        Assert.Equal("partial", (await owner.ResumeAsync(id, Token)).Messages[^1].Content);
        var baseline = await owner.RequestAsync("session.resume", new { session_id = id, omit_messages = true }, Token);
        var anchor = baseline.GetProperty("transcript_cursor").GetString();
        Assert.Equal("partial", baseline.GetProperty("partial_assistant").GetString());
        release.SetResult();
        Assert.Equal("partial and final", (await seen.NextAsync("message.complete")).Text);
        var frozen = await owner.RequestAsync("session.transcript",
            new { session_id = id, order = "latest", cursor = anchor }, Token);
        Assert.Equal(["before", "previous", "now"],
            frozen.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("text").GetString()));
        var previous = await viewer.ReadOlderAsync(live.OlderCursor!, Token);
        Assert.Equal("previous", Assert.Single(previous.Messages).Content);
        var first = await viewer.ReadOlderAsync(previous.OlderCursor!, Token);
        Assert.Equal("before", Assert.Single(first.Messages).Content);
        Assert.Null(first.OlderCursor);
        var final = await viewer.ResumeRecentAsync(id, 2, Token);
        Assert.False(final.IsRunning);
        Assert.Null(final.PartialAssistant);
        Assert.Equal(["now", "partial and final"], final.Messages.Select(m => m.Content));
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task AViewerCanReadOlderRowsDuringAnApprovalAndAnswerItOnce()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(call.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "declined")
            : new ChatMessage("assistant", "", [new ToolCall("write-id", "write_file",
                """{"path":"result.md","content":"requires approval"}""")]));
        await api.StartAsync(enableWorkspace: true);
        await using var owner = await api.ConnectAsync();
        var events = new Events(owner);
        var id = (await owner.CreateAsync(api.Workspace, cancellationToken: Token)).Id;
        await owner.SubmitAsync(id, "create a report", "original", Token);
        var original = (await events.NextAsync("approval.request")).Prompt!;
        await using var viewer = await api.ConnectAsync();
        var pending = await viewer.ResumeRecentAsync(id, 1, Token);
        var question = Assert.Single(pending.Prompts);
        Assert.Equal(original.Id, question.Id);
        Assert.Equal("write-id", Assert.Single(Assert.Single(pending.Messages).ToolCalls!).Id);
        var older = await viewer.ReadOlderAsync(pending.OlderCursor!, Token);
        var user = Assert.Single(older.Messages);
        Assert.Equal("create a report", user.Content);
        Assert.Equal("original", older.SubmissionIds[user.Sequence]);
        Assert.Single(api.Provider.Calls);
        await viewer.RespondAsync(question, "deny", Token);
        Assert.Equal("declined", (await events.NextAsync("message.complete")).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.RespondAsync(original, "once", Token));
        Assert.False(File.Exists(Path.Combine(api.Workspace, "result.md")));
        var completed = await viewer.ResumeRecentAsync(id, 2, Token);
        Assert.Empty(completed.Prompts);
        Assert.Equal("write-id", completed.Messages[0].ToolCallId);
        Assert.True(completed.Messages[0].IsError);
        Assert.Equal("declined", completed.Messages[1].Content);
    }

    [Fact]
    public async Task PagingAndReconnectPreserveTheQueueWithoutReleasingHeldWork()
    {
        await using var api = new LocalApi();
        api.Provider.Script = async call =>
        {
            call.Delta("waiting");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        await api.StartAsync();
        string id;
        GatewayReceipt queued;
        await using (var owner = await api.ConnectAsync())
        {
            var events = new Events(owner);
            id = (await owner.CreateAsync(cancellationToken: Token)).Id;
            await owner.SubmitAsync(id, "active", cancellationToken: Token);
            await events.NextAsync("message.delta");
            queued = await owner.SubmitAsync(id, "waiting for review", cancellationToken: Token);
            await using var viewer = await api.ConnectAsync();
            var seen = new Events(viewer);
            var pending = await viewer.ResumeRecentAsync(id, 1, Token);
            Assert.Equal(["active", "waiting for review"], pending.Pending.Select(row => row.Text));
            Assert.Equal("active", Assert.Single(pending.Messages).Content);
            await viewer.ReconnectAsync(Token);
            var snapshot = (await seen.NextAsync("session.snapshot")).Snapshot!;
            Assert.Equal("waiting", snapshot.PartialAssistant);
            Assert.Equal(queued.AdmissionId, snapshot.Pending[^1].AdmissionId);
            await viewer.InterruptAsync(id, true, Token);
            await events.NextAsync("message.complete");
            var held = await viewer.ResumeRecentAsync(id, 1, Token);
            Assert.True(held.QueueHeld);
            Assert.Equal(queued.AdmissionId, Assert.Single(held.Pending).AdmissionId);
        }
        await api.StartAsync();
        await using var next = await api.ConnectAsync();
        var restored = await next.ResumeRecentAsync(id, 1, Token);
        Assert.True(restored.QueueHeld);
        Assert.Equal(queued.AdmissionId, Assert.Single(restored.Pending).AdmissionId);
        Assert.DoesNotContain(restored.Messages, m => m.Content == "waiting for review");
        Assert.Single(api.Provider.Calls);
        await next.CancelAsync(queued, Token);
    }
}
