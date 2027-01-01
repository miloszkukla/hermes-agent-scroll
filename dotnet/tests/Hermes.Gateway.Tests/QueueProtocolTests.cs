using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class QueueProtocolTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReplayedQueueStateUsesSubmissionIdentityAndSeparatesQueueSettlementFromCompletion()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => events.Writer.TryWrite(item);
        var mounted = await peer.MountAsync(client, messages:
        [
            new { role = "user", row_id = 9, text = "same", display_metadata = new { submission_id = "input" } },
            new { role = "user", row_id = 10, text = "same", display_metadata = new { submission_id = "direct" } }
        ]);
        Assert.Equal("input", mounted.SubmissionIds[9]);
        Assert.Equal("direct", mounted.SubmissionIds[10]);
        await peer.EventAsync(new
        {
            type = "message.complete", session_id = "chat", seq = 3, replay_epoch = "epoch", execution_generation = 1,
            admission_id = "active", payload = new { text = "done", status = "complete" }
        });
        var replay = await peer.RequestAsync("session.events.since");
        await peer.ResultAsync(replay, new
        {
            replay_epoch = "epoch", latest_seq = 3, truncated = false, more = false,
            events = new object[]
            {
                new
                {
                    type = "session.info", session_id = "chat", seq = 1, replay_epoch = "epoch", execution_generation = 1,
                    payload = new
                    {
                        queue_held = true,
                        pending = new object[]
                        {
                            new { admission_id = "moving", input_id = "one", status = "started", steering = true, execution_generation = 1 },
                            new { admission_id = "queued", input_id = "two", text = "same", status = "queued", controls = new[] { "replace" } },
                            new { admission_id = "hidden", input_id = "three", text = "private", status = "queued", display_kind = "hidden" }
                        }
                    }
                },
                new
                {
                    type = "message.complete", session_id = "chat", seq = 2, replay_epoch = "epoch",
                    admission_id = "moving", payload = new { admission_id = "moving", outcome = "cancelled", text = "" }
                },
                new
                {
                    type = "message.complete", session_id = "chat", seq = 3, replay_epoch = "epoch", execution_generation = 1,
                    admission_id = "active", payload = new { text = "done", status = "complete" }
                }
            }
        });
        var info = await events.Reader.ReadAsync(Token);
        Assert.True(info.Replayed);
        Assert.True(info.QueueHeld);
        Assert.Equal(2, info.Pending!.Count);
        Assert.True(info.Pending[0].Steering);
        Assert.Equal(1, info.Pending[0].ExecutionGeneration);
        Assert.Empty(info.Pending[0].Controls);
        Assert.Equal(["replace"], info.Pending[1].Controls);
        var transfer = await events.Reader.ReadAsync(Token);
        Assert.True(transfer.IsQueueSettlement);
        Assert.Equal("moving", transfer.ReceiptId);
        var done = await events.Reader.ReadAsync(Token);
        Assert.False(done.IsQueueSettlement);
        Assert.Equal("active", done.ReceiptId);
        Assert.Null(done.Pending);
        Assert.Null(done.QueueHeld);

        var receipt = client.ReceiptAsync(info.Pending[0].AsReceipt("chat"), Token);
        var check = await peer.RequestAsync("prompt.receipt");
        Assert.Equal("moving", check.Params.GetProperty("admission_id").GetString());
        await peer.ResultAsync(check, new
        {
            @ref = new { session_id = "chat", profile_id = "default" }, admission_id = "moving",
            status = "terminal", outcome = "interrupted", steer_evidence = "needs_confirmation"
        });
        Assert.Equal("needs_confirmation", (await receipt).SteerEvidence);
    }

    [Fact]
    public async Task LostReplacementReceiptRetainsTheNewSubmissionKeyAndDoesNotSubmitAgain()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var receipt = new GatewayReceipt("chat", "one", "old", "queued", null, null);
        var replacement = client.ReplaceQueuedAsync(receipt, "edited", "stable-edit", Token);
        var request = await peer.RequestAsync("prompt.replace_queued");
        Assert.Equal("old", request.Params.GetProperty("admission_id").GetString());
        Assert.Equal("stable-edit", request.Params.GetProperty("submission_id").GetString());
        Assert.Equal("edited", request.Params.GetProperty("text").GetString());
        peer.Abort();
        var unknown = await Assert.ThrowsAsync<GatewaySubmissionException>(() => replacement);
        Assert.Equal("stable-edit", unknown.SubmissionId);
        var reconnect = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh");
        var replay = await next.RequestAsync("session.events.since");
        await next.ResultAsync(replay, new { replay_epoch = "epoch", truncated = true, snapshot_required = true });
        var resume = await next.RequestAsync("session.resume");
        await next.ReplySnapshotAsync(resume, 1, messages:
            [new { role = "user", row_id = 9, text = "edited", display_metadata = new { submission_id = "stable-edit" } }]);
        await reconnect;
        var hello = client.RequestAsync("ping", cancellationToken: Token);
        var ping = await next.RequestAsync("ping");
        await next.ResultAsync(ping, new { pong = true });
        await hello;
    }

    [Fact]
    public async Task AmbiguousRejectionAndLostCorrectionAckDoNotTriggerAutomaticResubmission()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var steer = client.SteerAsync("chat", "check", Token);
        var correction = await peer.RequestAsync("session.steer");
        Assert.Equal(1, correction.Params.GetProperty("execution_generation").GetInt64());
        await peer.ResultAsync(correction, new { status = "rejected", text = "check", execution_generation = 1, authority_epoch = 4 });
        Assert.False((await steer).TryGetProperty("delivered", out _));
        var bad = client.SteerAsync("chat", "again", Token);
        var stale = await peer.RequestAsync("session.steer");
        await peer.ResultAsync(stale, new { status = "rejected", text = "again", execution_generation = 0, delivered = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => bad);
        var lost = client.SteerAsync("chat", "new", Token);
        await peer.RequestAsync("session.steer");
        peer.Abort();
        await Assert.ThrowsAsync<IOException>(() => lost);
        Assert.False(client.IsConnected);
    }
}
