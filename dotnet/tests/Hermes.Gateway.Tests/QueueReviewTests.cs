using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class QueueReviewTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static object Row(string id, bool started = false, bool steering = false, int images = 0) => new
    {
        @ref = new { profile_id = "default", session_id = "chat" },
        admission_id = id, input_id = "input-" + id, text = "same", status = started ? "started" : "queued",
        execution_generation = started ? 1 : (int?)null, steering, attachment_count = images,
        controls = started ? Array.Empty<string>() : images > 0 ? ["send_next"] : ["replace", "send_next", "steer"]
    };

    static object[] Inputs(bool active = true) => active
        ? [Row("parent", true), Row("first"), Row("transferring", true, true), Row("last", images: 2)]
        : [Row("first"), Row("last", images: 2)];

    static object Snapshot(bool active = true, string source = "gui") => new
    {
        session_id = "chat", profile_id = "default", source, execution_generation = 1, queue_held = !active,
        running = active, active_admission_id = active ? "parent" : null, pending = Inputs(active)
    };

    static object Receipt(string id, int? generation = null) => new
    {
        @ref = new { session_id = "chat", profile_id = "default" }, admission_id = id,
        status = generation == null ? "queued" : "started", execution_generation = generation
    };

    static async Task<Peer> Connect(TestGateway server, GatewayClient client, bool native = true)
    {
        var open = client.ConnectAsync(server.Endpoint, "review", Token);
        var peer = await server.HandshakeAsync("review", queueUpdates: native);
        await open;
        Assert.Equal(native, client.SupportsQueueUpdates);
        if (native) await peer.MountAsync(client);
        else
        {
            var mounted = client.ResumeAsync("chat", Token);
            await peer.ResultAsync(await peer.RequestAsync("session.resume"), new
            {
                session_id = "chat", subscription_id = "s", replay_epoch = "epoch", last_sequence = 0,
                revision = 1, execution_generation = 1, running = true, queue_held = false, pending = Inputs(),
                info = new { profile_id = "default", source = "gui" }
            });
            await mounted;
        }
        return peer;
    }

    static async Task<GatewayQueueSnapshot> Read(Peer peer, GatewayClient client, object? payload = null)
    {
        var read = client.ReadQueueAsync("chat", Token);
        var request = await peer.RequestAsync("prompt.queue_snapshot");
        Assert.Equal("chat", request.Params.String("session_id"));
        Assert.Single(request.Params.EnumerateObject());
        await peer.ResultAsync(request, payload ?? Snapshot());
        return await read;
    }

    static void CheckFence(Request request, bool active = true)
    {
        Assert.Equal("chat", request.Params.String("session_id"));
        Assert.Equal(1, request.Params.Long("execution_generation"));
        Assert.Equal(active ? "parent" : null, request.Params.String("active_admission_id"));
        Assert.Equal(!active, request.Params.Get("expected_queue_held").GetBoolean());
        Assert.Equal(["first", "last"], request.Params.Strings("expected_admission_ids"));
    }

    static async Task Ping(Peer peer, GatewayClient client)
    {
        var sentinel = client.RequestAsync("ping", cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("ping"), new { ok = true });
        Assert.True((await sentinel).Flag("ok"));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("move")]
    [InlineData("remove")]
    [InlineData("clear")]
    public async Task EditMoveRemoveAndClearAreBoundToOneOrderedSetOfWaitingRows(string action)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var review = await Read(peer, client);
        Assert.True(review.CanControlTurn);
        Assert.True(review.CanEdit);
        Assert.True(review.CanRemove);
        Assert.Equal(4, review.Pending.Count);
        Assert.Equal(["first", "last"], review.Queued.Select(p => p.AdmissionId));
        Assert.Equal(2, review.Queued[1].AttachmentCount);
        Assert.Throws<NotSupportedException>(() => ((IList<GatewayPending>)review.Queued).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<string>)review.Pending[1].Controls).Clear());
        var change = action switch
        {
            "edit" => client.EditQueuedAsync(review, "last", "changed caption", Token),
            "move" => client.MoveQueuedAsync(review, "last", 0, Token),
            "remove" => client.RemoveQueuedAsync(review, "last", Token),
            _ => client.ClearQueueAsync(review, Token)
        };
        var request = await peer.RequestAsync("prompt.update_queue");
        CheckFence(request);
        var args = request.Params;
        Assert.Equal(action, args.String("action"));
        Assert.Equal(action == "clear" ? null : "last", args.String("admission_id"));
        Assert.Equal(action == "move" ? 0L : null, args.Long("position"));
        Assert.Equal(action == "edit" ? "changed caption" : null, args.String("text"));
        Assert.Equal(action == "edit", args.String("submission_id") != null);
        Assert.False(string.IsNullOrWhiteSpace(args.String("request_id")));
        Assert.False(args.TryGetProperty("attachments", out _));
        string[] ids = action switch
        {
            "edit" => ["first", "replacement"], "move" => ["last", "first"], "remove" => ["first"], _ => []
        };
        string[] removed = action switch { "clear" => ["first", "last"], "move" => [], _ => ["last"] };
        await peer.ResultAsync(request, new
        {
            session_id = "chat", action, request_id = args.String("request_id"), execution_generation = 1,
            queue_held = false, admission_ids = ids, removed, receipt = action == "edit" ? Receipt("replacement") : null
        });
        var acknowledgement = await change;
        Assert.Equal(removed, acknowledgement.Removed);
        Assert.Equal(ids, acknowledgement.AdmissionIds);
        Assert.Equal(args.String("submission_id"), acknowledgement.Receipt?.SubmissionId);
        Assert.Equal(args.String("request_id"), acknowledgement.RequestId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ClearQueueAsync(review, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task RejectedChangesDoNotRemoveAnActiveOrInFlightRowOrBypassOwnerLimits()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var review = await Read(peer, client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RemoveQueuedAsync(review, "parent", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.MoveQueuedAsync(review, "transferring", 0, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.EditQueuedAsync(review, "missing", "edit", Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.MoveQueuedAsync(review, "last", 2, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.MoveQueuedAsync(review, "last", -1, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EditQueuedAsync(review, "first", "  ", Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.EditQueuedAsync(review, "first", new string('x', 262145), Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SteerQueuedAsync(review, "last", Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ReplaceQueuedAsync(review, "last", "caption", Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ResumeQueueAsync(review, Token));
        var api = await Read(peer, client, Snapshot(source: "api"));
        Assert.False(api.CanEdit);
        Assert.True(api.CanRemove);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.MoveQueuedAsync(api, "first", 1, Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.EditQueuedAsync(api, "first", "edit", Token));
        var automated = await Read(peer, client, Snapshot(source: "job"));
        Assert.False(automated.CanRemove);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ClearQueueAsync(automated, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("prompt.submit", true)]
    [InlineData("prompt.submit", false)]
    [InlineData("prompt.send_queued_next", true)]
    [InlineData("prompt.send_queued_next", false)]
    [InlineData("prompt.steer_queued", true)]
    [InlineData("prompt.replace_queued", true)]
    public async Task ReviewedNativeAdmissionChangesCarryActiveAndQueueFences(string method, bool active)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var review = await Read(peer, client, Snapshot(active));
        Assert.True(review.CanEnqueue);
        var admission = method switch
        {
            "prompt.submit" => client.EnqueueAsync(review, "follow up", Token),
            "prompt.send_queued_next" => client.SendQueuedNextAsync(review, "first", Token),
            "prompt.steer_queued" => client.SteerQueuedAsync(review, "first", Token),
            _ => client.ReplaceQueuedAsync(review, "first", "follow up", Token)
        };
        var request = await peer.RequestAsync(method);
        CheckFence(request, active);
        var fresh = method is "prompt.submit" or "prompt.replace_queued";
        Assert.Equal(method == "prompt.submit", request.Params.Flag("queued"));
        Assert.Equal(fresh, request.Params.String("submission_id") != null);
        Assert.Equal(method == "prompt.submit" ? null : "first", request.Params.String("admission_id"));
        var id = fresh ? "new" : "first";
        int? generation = method == "prompt.steer_queued" ? 1 : method == "prompt.send_queued_next" && !active ? 2 : null;
        await peer.ResultAsync(request, Receipt(id, generation));
        var acknowledged = await admission;
        Assert.Equal(id, acknowledged.AdmissionId);
        Assert.Equal(fresh ? request.Params.String("submission_id") : "input-first", acknowledged.SubmissionId);
        Assert.Equal(generation, acknowledged.ExecutionGeneration);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothOwnersTargetTheReviewedTurnAndNeverAReplacement(bool native)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        Task<GatewayQueueSnapshot> ReadTurn() => native ? Read(peer, client) : client.ReadQueueAsync("chat", Token);
        var steer = client.SteerAsync(await ReadTurn(), "follow up", Token);
        var command = await peer.RequestAsync("session.steer");
        Assert.Equal(1, command.Params.Long("execution_generation"));
        Assert.Equal(native ? "parent" : null, command.Params.String("active_admission_id"));
        Assert.Equal(native, command.Params.TryGetProperty("expected_queue_held", out _));
        await peer.ResultAsync(command, new { status = "queued", text = "follow up", execution_generation = 1 });
        Assert.Equal("queued", (await steer).String("status"));

        var stop = client.InterruptAsync(await ReadTurn(), true, Token);
        var interrupt = await peer.RequestAsync("session.interrupt");
        Assert.True(interrupt.Params.Flag("hold_queue"));
        Assert.Equal(1, interrupt.Params.Long("execution_generation"));
        Assert.Equal(native ? "parent" : null, interrupt.Params.String("active_admission_id"));
        Assert.Equal(native, interrupt.Params.TryGetProperty("expected_queue_held", out _));
        await peer.ResultAsync(interrupt, new
        {
            @ref = new { session_id = "chat", profile_id = "default" }, instance_id = "instance",
            execution_generation = 1, hold_stored = false
        });
        Assert.Equal(JsonValueKind.False, (await stop).Get("hold_stored").ValueKind);
        var stale = await ReadTurn();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Received += ev => { if (ev.Type == "message.start") completed.TrySetResult(); };
        await peer.EventAsync(new
        {
            type = "message.start", session_id = "chat", replay_epoch = "epoch", seq = 1, execution_generation = 2,
            admission_id = "first", payload = new { user_text = "same" }
        });
        await completed.Task.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SteerAsync(stale, "wrong target", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.InterruptAsync(stale, false, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task MainUsesMountedPendingEventsAndSupportsOnlyTheExactTextReplacement()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: false);
        var view = await client.ReadQueueAsync("chat", Token);
        Assert.False(view.SupportsQueueUpdates);
        Assert.True(view.CanControlTurn);
        Assert.False(view.CanEnqueue);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ClearQueueAsync(view, Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.RemoveQueuedAsync(view, "first", Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SteerQueuedAsync(view, "first", Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SendQueuedNextAsync(view, "first", Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.EnqueueAsync(view, "new", Token));
        var replacement = client.ReplaceQueuedAsync(view, "first", "replacement", Token);
        var request = await peer.RequestAsync("prompt.replace_queued");
        Assert.Equal("first", request.Params.String("admission_id"));
        Assert.Equal(4, request.Params.EnumerateObject().Count());
        await peer.ResultAsync(request, Receipt("replacement"));
        Assert.Equal("replacement", (await replacement).AdmissionId);
        var pending = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => pending.Writer.TryWrite(item);
        await peer.EventAsync(new
        {
            type = "session.info", session_id = "chat", seq = 1, replay_epoch = "epoch", execution_generation = 1,
            payload = new
            {
                running = true, queue_held = false, pending = new object[]
                {
                    Row("parent", true), Row("last"), Row("replacement"),
                    new { text = "private", display_kind = "hidden" }
                }
            }
        });
        var item = await pending.Reader.ReadAsync(Token);
        ((GatewayPending[])item.Pending!)[1] = new GatewayPending("substituted", "test", "", "queued");
        var changed = await client.ReadQueueAsync("chat", Token);
        Assert.Equal(["last", "replacement"], changed.Queued.Select(p => p.AdmissionId));
        await peer.EventAsync(new
        {
            type = "message.complete", session_id = "chat", seq = 2, replay_epoch = "epoch", execution_generation = 1,
            admission_id = "parent", payload = new { text = "end" }
        });
        await pending.Reader.ReadAsync(Token);
        Assert.False((await client.ReadQueueAsync("chat", Token)).CanControlTurn);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.InterruptAsync(changed, true, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task HeldResumeChecksExactOrderAndCanStartTheNextGeneration()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var view = await Read(peer, client, Snapshot(active: false));
        Assert.False(view.CanControlTurn);
        Assert.True(view.QueueHeld);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SteerAsync(view, "idle", Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.InterruptAsync(view, true, Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SteerQueuedAsync(view, "first", Token));
        var resume = client.ResumeQueueAsync(view, Token);
        var request = await peer.RequestAsync("prompt.resume_queue");
        CheckFence(request, active: false);
        await peer.ResultAsync(request, new
        {
            @ref = new { session_id = "chat", profile_id = "default" }, instance_id = "instance", execution_generation = 2
        });
        Assert.Equal(2, (await resume).Long("execution_generation"));
    }

    [Theory]
    [InlineData("session_id")]
    [InlineData("profile_id")]
    [InlineData("queued_ref")]
    [InlineData("queued_generation")]
    [InlineData("queued_steering")]
    [InlineData("text")]
    [InlineData("running")]
    [InlineData("queue_held")]
    [InlineData("active_admission_id")]
    [InlineData("duplicate")]
    [InlineData("image")]
    [InlineData("unknown_verb")]
    [InlineData("hidden")]
    [InlineData("too_many")]
    [InlineData("negative_generation")]
    public async Task RefuseUnscopedOrAmbiguousNativeRows(string field)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var payload = JsonSerializer.SerializeToNode(Snapshot())!;
        var rows = payload["pending"]!.AsArray();
        var first = rows[1]!;
        switch (field)
        {
            case "queued_ref": first["ref"]!["profile_id"] = "elsewhere"; break;
            case "queued_generation": first["execution_generation"] = 1; break;
            case "queued_steering": first["steering"] = true; break;
            case "text": first["text"] = new string('x', 262145); break;
            case "running": payload["running"] = false; break;
            case "duplicate": first["admission_id"] = "last"; break;
            case "image": first["attachment_count"] = 1; break;
            case "unknown_verb": first["controls"]![0] = "unknown"; break;
            case "hidden": first["display_kind"] = "hidden"; break;
            case "too_many": for (int i = 0; i < 10; i++) rows.Add(JsonSerializer.SerializeToNode(Row(i.ToString()))); break;
            case "negative_generation": payload["execution_generation"] = -1; break;
            default: payload[field] = "foreign"; break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(peer, client, payload));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("wrong_request")]
    [InlineData("wrong_action")]
    [InlineData("wrong_chat")]
    [InlineData("wrong_generation")]
    [InlineData("swapped")]
    [InlineData("removed")]
    [InlineData("receipt")]
    [InlineData("queue_held")]
    [InlineData("foreign")]
    [InlineData("status")]
    [InlineData("reused")]
    public async Task NeverAcceptAnEditWithADifferentTargetOrResultingOrder(string problem)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var review = await Read(peer, client);
        var edit = client.EditQueuedAsync(review, "first", "change", Token);
        var request = await peer.RequestAsync("prompt.update_queue");
        var result = JsonSerializer.SerializeToNode(new
        {
            session_id = "chat", action = "edit", request_id = request.Params.String("request_id"), execution_generation = 1,
            queue_held = false, admission_ids = new[] { "new", "last" }, removed = new[] { "first" }, receipt = Receipt("new")
        })!;
        switch (problem)
        {
            case "wrong_request": result["request_id"] = "other"; break;
            case "wrong_action": result["action"] = "clear"; break;
            case "wrong_chat": result["session_id"] = "foreign"; break;
            case "wrong_generation": result["execution_generation"] = 9; break;
            case "swapped": result["admission_ids"] = new JsonArray("last", "new"); break;
            case "removed": result["removed"] = new JsonArray("last"); break;
            case "receipt": result["receipt"] = null; break;
            case "queue_held": result["queue_held"] = true; break;
            case "foreign": result["receipt"]!["ref"]!["session_id"] = "foreign"; break;
            case "status": result["receipt"]!["status"] = "started"; break;
            case "reused":
                result["receipt"]!["admission_id"] = "parent";
                result["admission_ids"]![0] = "parent";
                break;
        }
        await peer.ResultAsync(request, result);
        await Assert.ThrowsAsync<InvalidDataException>(() => edit);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ClearQueueAsync(review, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyNativeCancelNeverUpgradesAnOldReceiptToANewActiveTurn(bool started)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var receipt = new GatewayReceipt("chat", "key", "target", started ? "started" : "queued", null, started ? 1 : null);
        var cancel = client.CancelAsync(receipt, Token);
        var call = await peer.RequestAsync("prompt.cancel");
        Assert.Equal(!started, call.Params.Flag("queued_only"));
        Assert.Equal(started ? 1L : null, call.Params.Long("execution_generation"));
        await peer.SendAsync(new
        {
            jsonrpc = "2.0", id = call.Id, error = new { code = -32000, message = started ? "generation_conflict" : "admission_started" }
        });
        await Assert.ThrowsAsync<GatewayRpcException>(() => cancel);
        await Ping(peer, client);
    }

    [Fact]
    public async Task LostEnqueueIsNeverReplayedAndReconnectInvalidatesEveryUnsentSelection()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var unused = await Read(peer, client);
        var current = await Read(peer, client);
        var enqueue = client.EnqueueAsync(current, "once", Token);
        var submission = await peer.RequestAsync("prompt.submit");
        CheckFence(submission);
        peer.Abort();
        var unknown = await Assert.ThrowsAsync<GatewaySubmissionException>(() => enqueue);
        Assert.Equal(submission.Params.String("submission_id"), unknown.SubmissionId);
        var reconnect = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh", queueUpdates: true);
        var replay = await next.RequestAsync("session.events.since");
        await next.ResultAsync(replay, new { replay_epoch = "epoch", truncated = true, snapshot_required = true });
        await next.ReplySnapshotAsync(await next.RequestAsync("session.resume"));
        await reconnect;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ClearQueueAsync(unused, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.InterruptAsync(unused, false, Token));
        await Ping(next, client);
    }

    [Fact]
    public async Task CancelledBeforeSendLeavesTheReviewUnusedAndADifferentMountCannotConsumeIt()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var stillValid = await Read(peer, client);
        var stale = await Read(peer, client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ClearQueueAsync(stillValid, new CancellationToken(canceled: true)));
        var edit = client.EditQueuedAsync(stillValid, "first", "sent exactly once", Token);
        var request = await peer.RequestAsync("prompt.update_queue");
        Assert.Equal("edit", request.Params.String("action"));
        await peer.MountAsync(client);
        await peer.ResultAsync(request, new { });
        var unknown = await Assert.ThrowsAsync<GatewaySubmissionException>(() => edit);
        Assert.Equal(request.Params.String("submission_id"), unknown.SubmissionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ClearQueueAsync(stale, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("message.complete")]
    [InlineData("message.start")]
    [InlineData("session.info")]
    public async Task CompletedOrReplacedParentFencesAWireWriteWhileEventProjectionIsBusy(string transition)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var reviewed = await Read(peer, client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        client.Received += ev =>
        {
            if (ev.Type != "message.delta") return;
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(15), Token);
        };
        try
        {
            await peer.EventAsync(new { type = "message.delta", session_id = "chat", seq = 1, replay_epoch = "epoch",
                execution_generation = 1, payload = new { text = "partial" } });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await peer.EventAsync(new { type = transition, session_id = "chat", seq = 2, replay_epoch = "epoch",
                execution_generation = transition == "message.start" ? 2 : 1, payload = new { running = false } });
            await Ping(peer, client);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.SteerAsync(reviewed, "withheld", Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.InterruptAsync(reviewed, true, Token));
            await Ping(peer, client);
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData("profile_id")]
    [InlineData("instance_id")]
    [InlineData("session_id")]
    [InlineData("delivered")]
    [InlineData("voice_stopped")]
    public async Task NativeTurnAcknowledgementsRejectForeignOwnersAndUnrelatedResponseShapes(string field)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var review = await Read(peer, client);
        var steer = client.SteerAsync(review, "exact", Token);
        var request = await peer.RequestAsync("session.steer");
        var reply = new JsonObject { ["status"] = "queued", ["text"] = "exact", ["execution_generation"] = 1 };
        reply[field] = field == "voice_stopped" ? true : "foreign";
        await peer.ResultAsync(request, reply);
        await Assert.ThrowsAsync<InvalidDataException>(() => steer);
        await Ping(peer, client);
    }

    [Fact]
    public async Task CancellationAfterDispatchConsumesTheReviewAndExplicitRefusalNeverTriggersFallback()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var review = await Read(peer, client);
        var pending = client.ClearQueueAsync(review, cancel.Token);
        var clear = await peer.RequestAsync("prompt.update_queue");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await peer.ResultAsync(clear, new { });
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ClearQueueAsync(review, Token));
        var latest = await Read(peer, client);
        var retry = client.RemoveQueuedAsync(latest, "first", Token);
        var remove = await peer.RequestAsync("prompt.update_queue");
        await peer.SendAsync(new { jsonrpc = "2.0", id = remove.Id, error = new { code = -32000, message = "queue_changed" } });
        var rejection = await Assert.ThrowsAsync<GatewayRpcException>(() => retry);
        Assert.Equal("queue_changed", rejection.Message);
        await Ping(peer, client);
    }
}
