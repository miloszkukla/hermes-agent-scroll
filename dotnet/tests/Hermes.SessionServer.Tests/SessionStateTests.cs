using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class SessionStateTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RepeatedCreateSubmitAndBranchStayIdempotentAcrossOwnerRestart()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        string session;
        string child;
        string? profile;
        string? instance;
        GatewayReceipt submission;
        object edit;
        await using (var client = await api.ConnectAsync())
        {
            var events = new Events(client);
            var chat = await client.CreateAsync(requestId: "create", cancellationToken: Token);
            session = chat.Id;
            profile = client.ProfileId;
            instance = client.InstanceId;
            submission = await client.SubmitAsync(session, "first", "input", Token);
            await events.NextAsync("message.complete");
            var snapshot = await client.ResumeAsync(session, Token);
            edit = new
            {
                session_id = session, operation = "branch", payload = new { title = "copy" }, request_id = "branch",
                expected_revision = snapshot.Revision, expected_generation = snapshot.ExecutionGeneration
            };
            var result = await client.RequestAsync("session.mutate", edit, Token);
            child = result.GetProperty("branched_session_id").GetString()!;
            Assert.Equal(2, (await client.ResumeAsync(child, Token)).Messages.Count);
        }
        await api.StartAsync();
        await using var resumed = await api.ConnectAsync();
        Assert.Equal(profile, resumed.ProfileId);
        Assert.NotEqual(instance, resumed.InstanceId);
        var original = await resumed.CreateAsync(requestId: "create", cancellationToken: Token);
        Assert.Equal(session, original.Id);
        Assert.Equal(2, original.Messages.Count);
        var repeated = await resumed.SubmitAsync(session, "first", "input", Token);
        Assert.Equal(submission.AdmissionId, repeated.AdmissionId);
        Assert.Equal("completed", repeated.Outcome);
        Assert.Single(api.Provider.Calls);
        var replay = await resumed.RequestAsync("session.mutate", edit, Token);
        Assert.Equal(child, replay.GetProperty("branched_session_id").GetString());
        Assert.Equal(2, (await resumed.ListAsync(cancellationToken: Token)).Count);
        await Assert.ThrowsAsync<GatewayRpcException>(() => resumed.CreateAsync(model: "other", requestId: "create", cancellationToken: Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => resumed.SubmitAsync(session, "different", "input", Token));
    }

    [Fact]
    public async Task RegistrationAndRevisionProtectAgainstStaleOrForeignMutations()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var session = await client.CreateAsync(cancellationToken: Token);
        var id = session.Id;
        api.Registry.Update(id, "changed through REST", true, null);
        var update = await events.NextAsync("session.updated");
        Assert.Equal(1, update.Payload.GetProperty("revision").GetInt64());
        var stale = await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("session.mutate",
            new { session_id = id, request_id = "stale", operation = "rename", expected_revision = 0, payload = new { title = "stale" } }, Token));
        Assert.Equal("revision_conflict", stale.Message);
        Assert.Equal("changed through REST", api.Registry.Get(id)!.Title);
        await client.RenameAsync(id, "fresh", Token);
        Assert.Equal("fresh", api.Registry.Get(id)!.Title);
        await client.ArchiveAsync(id, true, Token);
        Assert.Empty(await client.ListAsync(cancellationToken: Token));
        await client.ArchiveAsync(id, false, Token);
        Assert.True(Assert.Single(await client.ListAsync("fresh", Token)).IsPinned);
        using (api.Registry.BeginTurn(id))
        {
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitAsync(id, "busy", cancellationToken: Token));
            Assert.Throws<InvalidOperationException>(() => api.Registry.Delete(id));
        }
        await client.DetachAsync(id, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitAsync(id, "detached", cancellationToken: Token));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task HttpSuccessorsAdvanceTheReservedSessionOnlyAndRejectExpiredLeases()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var other = api.Registry.Create().Id;
        var first = api.Registry.BeginTurn(id);
        using (first)
        {
            long generation = api.Registry.State(id).Generation;
            Assert.Throws<InvalidOperationException>(() => api.Registry.AdvanceTurn(other, first));
            api.Registry.AdvanceTurn(id, first);
            Assert.Equal(generation + 1, api.Registry.State(id).Generation);
            Assert.Equal(0, api.Registry.State(other).Generation);
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitAsync(id, "busy", cancellationToken: Token));
        }
        using var second = api.Registry.BeginTurn(id);
        Assert.Throws<InvalidOperationException>(() => api.Registry.AdvanceTurn(id, first));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task QueuedInputCanBeCancelledAndStopFencesOneGeneration()
    {
        await using var api = new LocalApi();
        api.Provider.Script = async call =>
        {
            if (call.Messages[^1].Content != "running") return new ChatMessage("assistant", "next");
            call.Delta("partial");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var active = await client.SubmitAsync(id, "running", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var queued = await client.SubmitAsync(id, "cancel me", cancellationToken: Token);
        Assert.Equal("queued", queued.Status);
        Assert.Equal("cancelled", (await client.CancelAsync(queued, Token)).Outcome);
        var removed = await events.NextAsync("message.complete");
        Assert.True(removed.IsQueueSettlement);
        Assert.Equal(queued.AdmissionId, removed.ReceiptId);
        Assert.Throws<InvalidOperationException>(() => api.Registry.BeginTurn(id));
        await client.ReconnectAsync(Token);
        var paused = (await events.NextAsync("session.snapshot")).Snapshot!;
        Assert.True(paused.IsRunning);
        Assert.Equal("partial", paused.Messages[^1].Content);
        Assert.Equal(active.AdmissionId, Assert.Single(paused.Pending).AdmissionId);
        var correction = await client.SteerAsync(id, "feedback", Token);
        Assert.Equal("queued", correction.GetProperty("status").GetString());
        Assert.False(correction.TryGetProperty("delivered", out _));
        var stale = await Assert.ThrowsAsync<GatewayRpcException>(() =>
            client.RequestAsync("session.interrupt", new { session_id = id, execution_generation = 0 }, Token));
        Assert.Equal("generation_conflict", stale.Message);
        await client.InterruptAsync(id, Token);
        var lost = await events.NextAsync("status.update");
        Assert.Equal(correction.GetProperty("submission_id").GetString(), lost.Payload.GetProperty("submission_id").GetString());
        var done = await events.NextAsync("message.complete");
        Assert.Equal("interrupted", done.Payload.GetProperty("status").GetString());
        Assert.Equal("partial", done.Text);
        Assert.Equal("interrupted", (await client.ReceiptAsync(active, Token)).Outcome);
        var late = await client.SteerAsync(id, "late", Token);
        Assert.Equal("rejected", late.GetProperty("status").GetString());
        Assert.False(late.GetProperty("delivered").GetBoolean());
        Assert.DoesNotContain((await client.ResumeAsync(id, Token)).Messages, m => m.Content == "feedback" || m.Content == "late");
        var next = await client.SubmitAsync(id, "next", cancellationToken: Token);
        Assert.True(next.ExecutionGeneration > active.ExecutionGeneration);
        Assert.Equal("next", (await events.NextAsync("message.complete")).Text);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task QueuedUnicodeTextLeavesRoomForAReconnectSnapshot()
    {
        await using var api = new LocalApi();
        api.Provider.Script = async call =>
        {
            call.Delta("waiting");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        await client.SubmitAsync(id, "first", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var text = new string('界', 250_000);
        var queued = await client.SubmitAsync(id, text, cancellationToken: Token);
        var full = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SubmitAsync(id, text, cancellationToken: Token));
        Assert.Equal("queue_full", full.Message);
        await client.ReconnectAsync(Token);
        var snapshot = (await events.NextAsync("session.snapshot")).Snapshot!;
        Assert.Equal(2, snapshot.Pending.Count);
        Assert.Equal(text, snapshot.Pending[^1].Text);
        await client.CancelAsync(queued, Token);
        Assert.True((await events.NextAsync("message.complete")).IsQueueSettlement);
        await client.InterruptAsync(id, Token);
        Assert.Equal("interrupted", (await events.NextAsync("message.complete")).Payload.GetProperty("status").GetString());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task FailureDoesNotEchoProviderDetailsOrRepeatTheAdmission()
    {
        await using var api = new LocalApi();
        api.Provider.Script = _ => throw new InvalidOperationException("private-provider-secret");
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var receipt = await client.SubmitAsync(id, "fail", "retry", Token);
        var done = await events.NextAsync("message.complete");
        Assert.Equal("error", done.Payload.GetProperty("status").GetString());
        Assert.DoesNotContain("private-provider-secret", done.Payload.GetRawText());
        Assert.Equal("failed", (await client.ReceiptAsync(receipt, Token)).Outcome);
        Assert.Equal(receipt.AdmissionId, (await client.SubmitAsync(id, "fail", "retry", Token)).AdmissionId);
        Assert.Single(api.Provider.Calls);
    }
}
