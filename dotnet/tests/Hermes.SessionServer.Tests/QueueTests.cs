using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class QueueTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task<ChatMessage> BlockAsync(ModelCall call)
    {
        call.Delta("waiting");
        await Task.Delay(Timeout.Infinite, call.Token);
        throw new InvalidOperationException();
    }

    [Fact]
    public async Task InterruptingSubmitOnlyCancelsItsNamedPredecessorAfterAdmission()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => api.Provider.Calls.Count < 3
            ? BlockAsync(call) : Task.FromResult(new ChatMessage("assistant", "ok"));
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var active = await client.SubmitAsync(id, "start", "old", Token);
        await events.NextAsync("message.delta");
        var collision = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitInterruptingAsync(active, "next", "old", Token));
        Assert.Equal("submission_conflict", collision.Message);
        Assert.Equal("started", (await client.ReceiptAsync(active, Token)).Status);
        var next = await client.SubmitInterruptingAsync(active, "next", "new", Token);
        Assert.Equal(active.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        await events.NextAsync("message.delta");
        var retry = await client.SubmitInterruptingAsync(active, "next", "new", Token);
        Assert.Equal(next.AdmissionId, retry.AdmissionId);
        Assert.Equal("started", retry.Status);
        var later = await client.SubmitInterruptingAsync(active, "later", "last", Token);
        Assert.Equal("queued", later.Status);
        Assert.False(api.Provider.Calls.Last().Token.IsCancellationRequested);
        var stale = await Assert.ThrowsAsync<GatewayRpcException>(() => client.CancelAsync(next, Token));
        Assert.Equal("admission_started", stale.Message);
        Assert.False(api.Provider.Calls.Last().Token.IsCancellationRequested);
        await client.CancelAsync(retry, Token);
        Assert.Equal(next.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(later.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task EditRetiresOriginalOnceAndSendNextSkipsAheadWithoutInterruptingItsOwnRetry()
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (api.Provider.Calls.Count == 1) return await BlockAsync(call);
            if (api.Provider.Calls.Count == 2)
            {
                call.Delta("priority");
                await release.Task.WaitAsync(call.Token);
            }
            return new ChatMessage("assistant", "ok");
        };
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var running = await client.SubmitAsync(id, "ongoing", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var first = await client.SubmitAsync(id, "replace this", cancellationToken: Token);
        var middle = await client.SubmitAsync(id, "middle", cancellationToken: Token);
        var last = await client.SubmitAsync(id, "priority", cancellationToken: Token);
        var edit = await client.ReplaceQueuedAsync(first, "edited", "edit", Token);
        Assert.NotEqual(first.AdmissionId, edit.AdmissionId);
        Assert.Equal("cancelled", (await client.ReceiptAsync(first, Token)).Outcome);
        Assert.Equal(first.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(edit, await client.ReplaceQueuedAsync(first, "edited", "edit", Token));
        var collision = await Assert.ThrowsAsync<GatewayRpcException>(() => client.ReplaceQueuedAsync(middle, "edited", "edit", Token));
        Assert.Equal("admission_conflict", collision.Message);
        var changed = await Assert.ThrowsAsync<GatewayRpcException>(() => client.ReplaceQueuedAsync(first, "different", "edit", Token));
        Assert.Equal("admission_conflict", changed.Message);
        var snapshot = await client.ResumeAsync(id, Token);
        Assert.Equal(["ongoing", "middle", "priority", "edited"], snapshot.Pending.Select(q => q.Text));
        await client.SendQueuedNextAsync(last, Token);
        Assert.Equal(running.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal("interrupted", (await client.ReceiptAsync(running, Token)).Outcome);
        Assert.Equal("priority", (await events.NextAsync("message.delta")).Text);
        Assert.Equal("started", (await client.SendQueuedNextAsync(last, Token)).Status);
        release.SetResult();
        foreach (var expected in new[] { last, middle, edit })
        {
            var completed = await events.NextAsync("message.complete");
            Assert.Equal(expected.AdmissionId, completed.ReceiptId);
            Assert.Equal("completed", (await client.ReceiptAsync(expected, Token)).Outcome);
        }
        var saved = await client.ResumeAsync(id, Token);
        Assert.Equal(["ongoing", "priority", "middle", "edited"], saved.Messages.Where(m => m.Role == "user").Select(m => m.Content));
        Assert.Equal(4, api.Provider.Calls.Count);
        var done = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SendQueuedNextAsync(last, Token));
        Assert.Equal("admission_started", done.Message);
        Assert.Equal("completed", (await client.ReplaceQueuedAsync(first, "edited", "edit", Token)).Outcome);
    }

    [Fact]
    public async Task AnAttachmentStaysWithTheWholeAdmissionWhenPrioritizedFromAHeldQueue()
    {
        await using var api = new LocalApi();
        api.Provider.Script = call => api.Provider.Calls.Count == 1
            ? BlockAsync(call) : Task.FromResult(new ChatMessage("assistant", "received"));
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        await client.SubmitAsync(id, "ongoing", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var slash = await client.SubmitAsync(id, "/status", cancellationToken: Token);
        var image = new ChatAttachment("one.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var caption = await client.SubmitImagesAsync(id, "caption", [image], cancellationToken: Token);
        var waiting = await client.ResumeAsync(id, Token);
        Assert.Equal(["replace", "send_next"], waiting.Pending[1].Controls);
        Assert.Equal(["send_next"], waiting.Pending[2].Controls);
        foreach (var receipt in new[] { slash, caption })
        {
            var refused = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SteerQueuedAsync(receipt, Token));
            Assert.Equal("unsupported_control", refused.Message);
        }
        var edit = await Assert.ThrowsAsync<GatewayRpcException>(() => client.ReplaceQueuedAsync(caption, "plain", "edit", Token));
        Assert.Equal("unsupported_control", edit.Message);
        await client.InterruptAsync(id, true, Token);
        await events.NextAsync("message.complete");
        Assert.True((await client.ResumeAsync(id, Token)).QueueHeld);
        await client.SendQueuedNextAsync(caption, Token);
        Assert.Equal(caption.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(slash.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal(image, Assert.Single(api.Provider.Calls.ElementAt(1).Messages[^1].Attachments!));
    }

    [Fact]
    public async Task FullInboxRejectsDirectInputAndReturnsATransferToItsPlace()
    {
        await using var api = new LocalApi();
        api.Provider.Script = BlockAsync;
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        await client.SubmitAsync(id, "running", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var next = await client.SubmitAsync(id, "later", cancellationToken: Token);
        for (var i = 0; i < 24; i++)
            Assert.Equal("queued", (await client.SteerAsync(id, "a", Token)).GetProperty("status").GetString());
        var rejected = await client.SteerAsync(id, "b", Token);
        Assert.Equal("rejected", rejected.GetProperty("status").GetString());
        Assert.False(rejected.GetProperty("delivered").GetBoolean());
        var refused = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SteerQueuedAsync(next, Token));
        Assert.Equal("steer_unavailable", refused.Message);
        Assert.Equal(next, await client.ReceiptAsync(next, Token));
        var stale = await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("session.steer",
            new { session_id = id, text = "stale", execution_generation = 0 }, Token));
        Assert.Equal("generation_conflict", stale.Message);
        await client.InterruptAsync(id, true, Token);
        await events.NextAsync("message.complete");
        var held = await client.ResumeAsync(id, Token);
        Assert.True(held.QueueHeld);
        Assert.False(Assert.Single(held.Pending).Steering);
        Assert.Single(held.Messages, m => m.Role == "user");
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task GracefulShutdownParksUndrainedTransfersAfterTheWorkerStops()
    {
        await using var api = new LocalApi();
        api.Provider.Script = BlockAsync;
        await api.StartAsync();
        GatewayReceipt primary, transferred;
        await using (var client = await api.ConnectAsync())
        {
            var events = new Events(client);
            var id = (await client.CreateAsync(cancellationToken: Token)).Id;
            primary = await client.SubmitAsync(id, "running", cancellationToken: Token);
            await events.NextAsync("message.delta");
            var queued = await client.SubmitAsync(id, "feedback", cancellationToken: Token);
            transferred = await client.SteerQueuedAsync(queued, Token);
        }
        await api.StartAsync();
        await using var after = await api.ConnectAsync();
        Assert.Equal("interrupted", (await after.ReceiptAsync(primary, Token)).Outcome);
        Assert.Equal("queued", (await after.ReceiptAsync(transferred, Token)).Status);
        var restored = await after.ResumeAsync(primary.SessionId, Token);
        Assert.True(restored.QueueHeld);
        Assert.Equal("feedback", Assert.Single(restored.Pending).Text);
        Assert.DoesNotContain(restored.Messages, m => m.Content == "feedback");
        Assert.Single(api.Provider.Calls);
    }
}
