using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class DispatchPauseTests
{
    const string Reason = "local operator notes";
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task Refused(Func<Task> action, string reason = "dispatch_paused")
    {
        var error = await Assert.ThrowsAsync<GatewayRpcException>(action);
        Assert.Equal(reason, error.Message);
        Assert.DoesNotContain(Reason, error.ToString());
    }

    [Fact]
    public async Task LocalAndGlobalPausesRejectNewWorkButHistoryReceiptsAndStagedImagesRemainAvailable()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var sent = await viewer.SubmitAsync(id, "earlier", "once", Token);
        await events.NextAsync("message.complete");
        var file = await viewer.RequestAsync("image.attach_bytes", new
        {
            session_id = id, filename = "one.gif", content_base64 = "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="
        }, Token);
        var image = new { session_id = id, submission_id = "fresh", text = "next", attachments = new[] { file } };
        api.Host.Pause.Engage(Reason);
        api.Host.Pause.Engage(Reason, global: true);
        await Refused(() => viewer.RequestAsync("prompt.submit", image, Token));
        await Refused(() => viewer.RequestAsync("session.resume_dispatch", new { session_id = id }, Token), "unknown_method");
        Assert.True(api.Host.Pause.IsPaused);
        var replay = await viewer.SubmitAsync(id, "earlier", "once", Token);
        Assert.Equal(sent.AdmissionId, replay.AdmissionId);
        Assert.Equal("completed", replay.Outcome);
        Assert.Equal(replay, await viewer.ReceiptAsync(sent, Token));
        await Refused(() => viewer.SubmitAsync(id, "different", "once", Token), "submission_conflict");
        var snapshot = await viewer.RequestAsync("session.resume", new { session_id = id }, Token);
        Assert.DoesNotContain(Reason, snapshot.GetRawText());
        Assert.Empty(snapshot.GetProperty("pending").EnumerateArray());
        Assert.Equal(1, snapshot.GetProperty("execution_generation").GetInt64());
        Assert.Equal(2, snapshot.GetProperty("message_count").GetInt32());
        Assert.True(api.Host.Pause.Resume());
        await Refused(() => viewer.RequestAsync("prompt.submit", image, Token));
        Assert.Single(api.Provider.Calls);
        Assert.True(api.Host.Pause.Resume(global: true));
        await viewer.RequestAsync("prompt.submit", image, Token);
        await events.NextAsync("message.complete");
        Assert.Equal("one.gif", Assert.Single(api.Provider.Calls.Last().Messages[^1].Attachments!).Name);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task ReuploadingAFullyStagedImageBatchAfterPauseDoesNotExhaustTheViewer()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var images = Enumerable.Range(1, Hermes.Application.Attachments.Limit)
            .Select(i => new ChatAttachment($"image-{i}.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="))
            .ToArray();
        api.Host.Pause.Engage(Reason);
        for (int attempt = 0; attempt < 2; attempt++)
            await Refused(() => viewer.SubmitImagesAsync(id, "batch", images, "photos", Token));
        Assert.Empty(api.Provider.Calls);
        Assert.True(api.Host.Pause.Resume());
        var accepted = await viewer.SubmitImagesAsync(id, "batch", images, "photos", Token);
        await events.NextAsync("message.complete");
        api.Host.Pause.Engage(Reason);
        var retry = await viewer.SubmitImagesAsync(id, "batch", images, "photos", Token);
        Assert.Equal(accepted.AdmissionId, retry.AdmissionId);
        Assert.Equal("completed", retry.Outcome);
        Assert.Equal(images, Assert.Single(api.Provider.Calls).Messages[^1].Attachments);
    }

    [Fact]
    public async Task PausedAdmissionsCannotInterruptSteerReplaceOrReleaseTheCurrentQueue()
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            call.Delta("active");
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "done");
        };
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var active = await viewer.SubmitAsync(id, "active", "active", Token);
        await events.NextAsync("message.delta");
        var queued = await viewer.SubmitAsync(id, "wait", "wait", Token);
        var cancel = await viewer.SubmitAsync(id, "cancel", cancellationToken: Token);
        api.Host.Pause.Engage(Reason);
        await Refused(() => viewer.RequestAsync("prompt.submit", new
        {
            session_id = id, submission_id = "interrupt", interrupt_admission_id = active.AdmissionId, text = "replace"
        }, Token));
        await Refused(() => viewer.RequestAsync("session.steer", new
        {
            session_id = id, execution_generation = 1, text = "direct correction"
        }, Token));
        await Refused(() => viewer.SteerQueuedAsync(queued, Token));
        await Refused(() => viewer.SendQueuedNextAsync(queued, Token));
        await Refused(() => viewer.ReplaceQueuedAsync(queued, "new", "replacement", Token));
        await Refused(() => viewer.ResumeQueueAsync(id, Token));
        Assert.Equal("cancelled", (await viewer.CancelAsync(cancel, Token)).Outcome);
        await events.NextAsync("message.complete");
        Assert.Equal("started", (await viewer.ReceiptAsync(active, Token)).Status);
        Assert.Equal(queued, await viewer.SubmitAsync(id, "wait", "wait", Token));
        Assert.False(Assert.Single(api.Provider.Calls).Token.IsCancellationRequested);
        Assert.True(api.Host.Pause.Resume());
        release.SetResult();
        Assert.Equal(active.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        await viewer.ReconnectAsync(Token);
        var held = (await events.NextAsync("session.snapshot")).Snapshot!;
        Assert.True(held.QueueHeld);
        Assert.False(held.IsRunning);
        Assert.Equal("wait", Assert.Single(held.Pending).Text);
        await Refused(() => viewer.SubmitAsync(id, "new", cancellationToken: Token), "queue_held");
        Assert.Single(api.Provider.Calls);
        await viewer.ResumeQueueAsync(id, Token);
        Assert.Equal(queued.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task NoViewerIsNeededToHoldTheNextTurnAndAProcessRestartDoesNotReplayIt()
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            call.Delta("running");
            await release.Task.WaitAsync(call.Token);
            return new("assistant", "finished");
        };
        await api.StartAsync();
        GatewayReceipt queued;
        await using (var viewer = await api.ConnectAsync())
        {
            var events = new Events(viewer);
            var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
            await viewer.SubmitAsync(id, "active", cancellationToken: Token);
            await events.NextAsync("message.delta");
            queued = await viewer.SubmitAsync(id, "pending", cancellationToken: Token);
            api.Host.Pause.Engage(Reason, global: true);
            release.SetResult();
            var complete = await events.NextAsync("message.complete");
            Assert.True(api.Host.Pause.Resume(global: true));
            Assert.Contains(events.All, e => e.Type == "session.info" && e.QueueHeld == true && e.Sequence < complete.Sequence);
            Assert.True((await viewer.ResumeAsync(id, Token)).QueueHeld);
            Assert.Single(api.Provider.Calls);
        }
        await api.StartAsync();
        await using var next = await api.ConnectAsync();
        var observed = new Events(next);
        var resumed = await next.ResumeAsync(queued.SessionId, Token);
        Assert.True(resumed.QueueHeld);
        Assert.Equal(queued.AdmissionId, Assert.Single(resumed.Pending).AdmissionId);
        Assert.Single(api.Provider.Calls);
        await next.SendQueuedNextAsync(queued, Token);
        Assert.Equal(queued.AdmissionId, (await observed.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HeldQueuePrecedesTurnFinishingAndRequiresReviewedReleaseAfterRestart(bool fail)
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (api.Provider.Calls.Count > 1) return new("assistant", "next");
            call.Delta("active");
            await release.Task.WaitAsync(call.Token);
            if (fail) throw new InvalidOperationException("Synthetic failure");
            return new("assistant", "finished");
        };
        await api.StartAsync();
        GatewayReceipt queued;
        await using (var viewer = await api.ConnectAsync())
        {
            var events = new Events(viewer);
            var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
            await viewer.SubmitAsync(id, "active", cancellationToken: Token);
            await events.NextAsync("message.delta");
            queued = await viewer.SubmitAsync(id, "hold this", cancellationToken: Token);
            api.Host.Pause.Engage(Reason);
            release.SetResult();
            var finishing = await events.NextAsync("turn.finishing");
            Assert.True(api.Host.Pause.Resume());
            Assert.Contains(events.All, e => e.Type == "session.info" && e.QueueHeld == true && e.Sequence < finishing.Sequence);
            var complete = await events.NextAsync("message.complete");
            Assert.Equal(fail ? "error" : "complete", complete.Payload.GetProperty("status").GetString());
            Assert.Single(api.Provider.Calls);
        }
        await api.StartAsync();
        await using var next = await api.ConnectAsync();
        var observed = new Events(next);
        await next.ResumeAsync(queued.SessionId, Token);
        await Refused(() => next.SubmitAsync(queued.SessionId, "unrelated", cancellationToken: Token), "queue_held");
        var review = await next.ReadQueueAsync(queued.SessionId, Token);
        Assert.True(review.QueueHeld);
        Assert.Equal(queued.AdmissionId, Assert.Single(review.Queued).AdmissionId);
        Assert.Single(api.Provider.Calls);
        await next.ResumeQueueAsync(review, Token);
        Assert.Equal(queued.AdmissionId, (await observed.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task EarlierManualHoldKeepsItsNormalReleasePolicyAcrossAnOperatorPause()
    {
        await using var api = new LocalApi();
        api.Provider.Script = async call =>
        {
            if (api.Provider.Calls.Count > 1) return new("assistant", "next");
            call.Delta("active");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var events = new Events(viewer);
        var id = (await viewer.CreateAsync(cancellationToken: Token)).Id;
        var active = await viewer.SubmitAsync(id, "active", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var queued = await viewer.SubmitAsync(id, "manually held", cancellationToken: Token);
        await viewer.InterruptAsync(id, true, Token);
        Assert.Equal(active.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.True((await viewer.ResumeAsync(id, Token)).QueueHeld);
        api.Host.Pause.Engage(Reason);
        await Refused(() => viewer.SubmitAsync(id, "resume", "new", Token));
        Assert.True((await viewer.ResumeAsync(id, Token)).QueueHeld);
        Assert.Single(api.Provider.Calls);
        Assert.True(api.Host.Pause.Resume());
        var fresh = await viewer.SubmitAsync(id, "resume", "new", Token);
        Assert.Equal(queued.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(fresh.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.False((await viewer.ResumeAsync(id, Token)).QueueHeld);
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task ExistingWorkspaceApprovalCanSettleWhilePaused()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => Task.FromResult(call.Messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "settled")
            : new ChatMessage("assistant", "", [new ToolCall("write-id", "write_file",
                """{"path":"approved.md","content":"approved only"}""")]));
        await api.StartAsync(enableWorkspace: true);
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        await client.SubmitAsync(id, "write", cancellationToken: Token);
        var original = (await events.NextAsync("approval.request")).Prompt!;
        api.Host.Pause.Engage(Reason);
        await client.ReconnectAsync(Token);
        var prompt = Assert.Single((await events.NextAsync("session.snapshot")).Snapshot!.Prompts);
        Assert.Equal(original.Id, prompt.Id);
        await client.RespondAsync(prompt, "once", Token);
        Assert.Equal("settled", (await events.NextAsync("message.complete")).Text);
        Assert.Equal("approved only", await File.ReadAllTextAsync(Path.Combine(api.Workspace, "approved.md"), Token));
        await Refused(() => client.SubmitAsync(id, "write again", cancellationToken: Token));
        Assert.Equal(2, api.Provider.Calls.Count);
        Assert.DoesNotContain(events.All, e => e.Payload.GetRawText().Contains(Reason));
    }
}
