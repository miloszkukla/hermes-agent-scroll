using Hermes.Core;
using Hermes.Gateway;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer.Tests;

public sealed class SteeringTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static TaskCompletionSource BlockFirstRequest(LocalApi api, bool tool = true)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (api.Provider.Calls.Count > 1) return new ChatMessage("assistant", "corrected");
            call.Delta("draft");
            await release.Task.WaitAsync(call.Token);
            return new ChatMessage("assistant", "draft", tool ? [new ToolCall("first", "unsupported", "{}")] : null);
        };
        return release;
    }

    [Fact]
    public async Task IdenticalDirectAndTransferredInputsKeepTheirIdentityAcrossViewerLoss()
    {
        await using var api = new LocalApi();
        var release = BlockFirstRequest(api);
        await api.StartAsync();
        GatewayReceipt active, queued;
        string direct;
        await using (var client = await api.ConnectAsync())
        {
            var events = new Events(client);
            var id = (await client.CreateAsync(cancellationToken: Token)).Id;
            active = await client.SubmitAsync(id, "start", "first", Token);
            await events.NextAsync("message.delta");
            queued = await client.SubmitAsync(id, "same", "row", Token);
            var pending = Assert.Single((await events.NextAsync("session.info")).Pending!, x => x.InputId == "row");
            Assert.Equal(["steer", "replace", "send_next"], pending.Controls);
            var steer = await client.SteerAsync(id, "same", Token);
            direct = steer.GetProperty("submission_id").GetString()!;
            Assert.Equal("queued", steer.GetProperty("status").GetString());
            Assert.False(steer.TryGetProperty("delivered", out _));
            var transfer = await client.SteerQueuedAsync(pending.AsReceipt(id), Token);
            Assert.Equal("started", transfer.Status);
            Assert.Null(transfer.Outcome);
            Assert.Equal(active.ExecutionGeneration, transfer.ExecutionGeneration);
            Assert.Equal(transfer, await client.SteerQueuedAsync(queued, Token));
        }

        await using var observer = await api.ConnectAsync();
        var seen = new Events(observer);
        var snapshot = await observer.ResumeAsync(active.SessionId, Token);
        var incoming = Assert.Single(snapshot.Pending, q => q.Steering);
        Assert.Equal(queued.AdmissionId, incoming.AdmissionId);
        Assert.Empty(incoming.Controls);
        Assert.Equal("started", (await observer.ReceiptAsync(queued, Token)).Status);
        Assert.Single(snapshot.SubmissionIds);
        release.SetResult();

        var interim = await seen.NextAsync("message.interim");
        Assert.Equal("draft", interim.Text);
        Assert.True(interim.Payload.GetProperty("already_streamed").GetBoolean());
        foreach (var expected in new[] { direct, queued.SubmissionId })
        {
            var message = await seen.NextAsync("message.start");
            Assert.Equal("same", message.Text);
            Assert.Equal(expected, message.Payload.GetProperty("user_submission_id").GetString());
            Assert.Equal(active.ExecutionGeneration, message.ExecutionGeneration);
        }
        var completed = await seen.NextAsync("message.complete");
        Assert.False(completed.IsQueueSettlement);
        Assert.Equal("corrected", completed.Text);
        Assert.Equal(active.AdmissionId, completed.ReceiptId);
        var retired = await seen.NextAsync("message.complete");
        Assert.True(retired.IsQueueSettlement);
        Assert.Equal("steered", retired.Payload.GetProperty("outcome").GetString());
        Assert.Equal(queued.AdmissionId, retired.ReceiptId);
        var receipt = await observer.ReceiptAsync(queued, Token);
        Assert.Equal("terminal", receipt.Status);
        Assert.Equal("steered", receipt.Outcome);
        Assert.Equal(receipt, await observer.SteerQueuedAsync(queued, Token));
        Assert.Equal("completed", (await observer.ReceiptAsync(active, Token)).Outcome);
        var final = await observer.ResumeAsync(active.SessionId, Token);
        Assert.False(final.IsRunning);
        Assert.Empty(final.Pending);
        Assert.Equal(["start", "draft", "same", "same", "corrected"], final.Messages.Where(m => m.Role != "tool").Select(m => m.Content));
        Assert.Equal("tool", final.Messages[2].Role);
        Assert.Equal("first", final.Messages[2].ToolCallId);
        Assert.Equal(["first", direct, "row"], final.Messages.Where(m => m.Role == "user")
            .Select(m => final.SubmissionIds[m.Sequence]));
        Assert.Equal(2, api.Provider.Calls.Count);
        // Providers receive alternating roles. Adjacent user rows retain both bodies.
        Assert.Equal("same\n\nsame", api.Provider.Calls.Last().Messages[^1].Content);
    }

    [Fact]
    public async Task FinalTextLeavesAnUnconsumedTransferInQueueButContinuesDirectInput()
    {
        await using var api = new LocalApi();
        var release = BlockFirstRequest(api, tool: false);
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var active = await client.SubmitAsync(id, "start", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var first = await client.SubmitAsync(id, "queued first", cancellationToken: Token);
        var transfer = await client.SubmitAsync(id, "held place", cancellationToken: Token);
        var joined = await client.SteerQueuedAsync(transfer, Token);
        Assert.Equal(active.ExecutionGeneration, joined.ExecutionGeneration);
        var direct = await client.SteerAsync(id, "direct", Token);
        release.SetResult();
        foreach (var receipt in new[] { active, first, transfer })
        {
            var completed = await events.NextAsync("message.complete");
            Assert.False(completed.IsQueueSettlement);
            Assert.Equal(receipt.AdmissionId, completed.ReceiptId);
            Assert.Equal("completed", (await client.ReceiptAsync(receipt, Token)).Outcome);
        }
        Assert.True((await client.ReceiptAsync(transfer, Token)).ExecutionGeneration > joined.ExecutionGeneration);
        var saved = await client.ResumeAsync(id, Token);
        var users = saved.Messages.Where(m => m.Role == "user").ToArray();
        Assert.Equal(["start", "direct", "queued first", "held place"], users.Select(m => m.Content));
        Assert.Equal(direct.GetProperty("submission_id").GetString(), saved.SubmissionIds[users[1].Sequence]);
        Assert.Equal(4, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task FailedSettlementLeavesUncertainReceiptsAndNeverRunsTheTransferAgain()
    {
        await using var api = new LocalApi();
        var release = BlockFirstRequest(api);
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var active = await client.SubmitAsync(id, "start", "first", Token);
        await events.NextAsync("message.delta");
        var queued = await client.SubmitAsync(id, "feedback", "transfer", Token);
        await client.SteerQueuedAsync(queued, Token);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(api.Host.Profile.Home, "api-sessions.db"), Pooling = false
        }.ToString());
        db.Open();
        using var fail = db.CreateCommand();
        fail.CommandText = """
            CREATE TRIGGER reject_settlement BEFORE UPDATE OF status ON admissions
            WHEN OLD.status='started' BEGIN SELECT RAISE(FAIL, 'test only'); END;
            """;
        fail.ExecuteNonQuery();
        release.SetResult();
        var done = await events.NextAsync("message.complete");
        Assert.Equal("error", done.Payload.GetProperty("status").GetString());
        Assert.Equal(active.AdmissionId, done.ReceiptId);
        Assert.Equal("unknown", (await client.ReceiptAsync(active, Token)).Status);
        Assert.Equal("unknown", (await client.ReceiptAsync(queued, Token)).Status);
        Assert.Equal("unknown", (await client.SubmitAsync(id, "feedback", "transfer", Token)).Status);
        var snapshot = await client.ResumeAsync(id, Token);
        Assert.Single(snapshot.Messages, m => m.Content == "feedback");
        Assert.Equal(["unknown", "unknown"], snapshot.Pending.Select(r => r.Status));
        Assert.False(snapshot.IsRunning);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task WithdrawalCancelsOneTransferAndStopRestoresTheOtherAtItsOriginalPosition()
    {
        await using var api = new LocalApi();
        BlockFirstRequest(api);
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var active = await client.SubmitAsync(id, "start", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var a = await client.SubmitAsync(id, "a", cancellationToken: Token);
        var b = await client.SubmitAsync(id, "b", cancellationToken: Token);
        var c = await client.SubmitAsync(id, "c", cancellationToken: Token);
        var d = await client.SubmitAsync(id, "d", cancellationToken: Token);
        await client.SteerQueuedAsync(b, Token);
        var transfer = await client.SteerQueuedAsync(d, Token);
        var stale = await Assert.ThrowsAsync<GatewayRpcException>(() => client.CancelAsync(d, Token));
        Assert.Equal("admission_started", stale.Message);
        Assert.Equal("cancelled", (await client.CancelAsync(transfer, Token)).Outcome);
        Assert.Equal(d.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        Assert.Equal("cancelled", (await client.CancelAsync(d, Token)).Outcome);
        await client.InterruptAsync(id, true, Token);
        Assert.Equal(active.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
        var parked = await events.NextAsync("session.info");
        Assert.True(parked.QueueHeld);
        Assert.Equal([a.AdmissionId, b.AdmissionId, c.AdmissionId], parked.Pending!.Select(q => q.AdmissionId));
        var restored = await client.ReceiptAsync(b, Token);
        Assert.Equal("queued", restored.Status);
        Assert.Null(restored.ExecutionGeneration);
        var idle = await Assert.ThrowsAsync<GatewayRpcException>(() => client.SteerQueuedAsync(b, Token));
        Assert.Equal("session_idle", idle.Message);
        var replacement = await client.ReplaceQueuedAsync(a, "edited", "replacement", Token);
        Assert.Equal("queued", replacement.Status);
        Assert.True((await events.NextAsync("message.complete")).IsQueueSettlement);
        await client.ReconnectAsync(Token);
        var held = (await events.NextAsync("session.snapshot")).Snapshot!;
        Assert.True(held.QueueHeld);
        Assert.False(held.IsRunning);
        Assert.Equal(["b", "c", "edited"], held.Pending.Select(q => q.Text));
        Assert.All(held.Pending, q => Assert.False(q.Steering));
        Assert.Single(api.Provider.Calls);
        await client.ResumeQueueAsync(id, Token);
        foreach (var receipt in new[] { b, c, replacement })
        {
            var done = await events.NextAsync("message.complete");
            Assert.Equal(receipt.AdmissionId, done.ReceiptId);
            Assert.Equal("completed", (await client.ReceiptAsync(receipt, Token)).Outcome);
        }
        Assert.False((await client.ResumeAsync(id, Token)).QueueHeld);
        Assert.Equal(["start", "b", "c", "edited"], api.Provider.Calls.Select(call => call.Messages[^1].Content));
    }

    [Theory]
    [InlineData(false, "needs_confirmation")]
    [InlineData(true, "consumed")]
    public async Task InterruptAfterCommitNeverRepeatsTheInputAndEvidenceSurvivesRestart(bool toolReply, string evidence)
    {
        await using var api = new LocalApi();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Provider.Script = async call =>
        {
            if (api.Provider.Calls.Count == 1)
            {
                call.Delta("first");
                await release.Task.WaitAsync(call.Token);
                return new ChatMessage("assistant", "first", [new ToolCall("first", "unsupported", "{}")]);
            }
            if (toolReply && api.Provider.Calls.Count == 2)
                return new ChatMessage("assistant", "", [new ToolCall("missing", "unsupported", "{}")]);
            call.Delta("waiting");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        await api.StartAsync();
        GatewayReceipt correction;
        await using (var client = await api.ConnectAsync())
        {
            var events = new Events(client);
            var id = (await client.CreateAsync(cancellationToken: Token)).Id;
            var active = await client.SubmitAsync(id, "original", cancellationToken: Token);
            await events.NextAsync("message.delta");
            correction = await client.SubmitAsync(id, "change", "correction", Token);
            await client.SteerQueuedAsync(correction, Token);
            release.SetResult();
            Assert.Equal("waiting", (await events.NextAsync("message.delta")).Text);
            var tooLate = await Assert.ThrowsAsync<GatewayRpcException>(() => client.CancelAsync(correction, Token));
            Assert.Equal("admission_started", tooLate.Message);
            await client.InterruptAsync(id, true, Token);
            Assert.Equal(active.AdmissionId, (await events.NextAsync("message.complete")).ReceiptId);
            var retired = await events.NextAsync("message.complete");
            Assert.Equal(correction.AdmissionId, retired.ReceiptId);
            Assert.Equal("cancelled", retired.Payload.GetProperty("outcome").GetString());
            Assert.Equal(evidence, (await client.ReceiptAsync(correction, Token)).SteerEvidence);
        }
        await api.StartAsync();
        await using var next = await api.ConnectAsync();
        var chat = await next.ResumeAsync(correction.SessionId, Token);
        var saved = Assert.Single(chat.Messages, m => m.Content == "change");
        Assert.Equal("correction", chat.SubmissionIds[saved.Sequence]);
        Assert.Empty(chat.Pending);
        Assert.False(chat.QueueHeld);
        var prior = await next.ReceiptAsync(correction, Token);
        Assert.Equal("terminal", prior.Status);
        Assert.Equal("interrupted", prior.Outcome);
        Assert.Equal(evidence, prior.SteerEvidence);
        var refused = await Assert.ThrowsAsync<GatewayRpcException>(() => next.SteerQueuedAsync(correction, Token));
        Assert.Equal("admission_started", refused.Message);
        Assert.Equal(correction.AdmissionId, (await next.SubmitAsync(chat.Id, "change", "correction", Token)).AdmissionId);
        Assert.Equal(toolReply ? 3 : 2, api.Provider.Calls.Count);
    }
}
