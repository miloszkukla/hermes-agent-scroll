using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using static Hermes.Gateway.GatewayControlAction;

namespace Hermes.Gateway.Tests;

public sealed partial class SessionControlTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;
    const double Created = 1700000000.123456;
    const string Title = "Review release notes";

    static object Cards(string revision = "r1", string status = "active", string title = Title) => new
    {
        revision,
        updated_at = Created + 10,
        goal = new
        {
            title, status, turns_used = 2, max_turns = 8, created_at = Created, updated_at = Created + 10,
            contract = new { outcome = "Ready", verification = "Reviewed", constraints = "Text only", boundaries = "", stop_when = "" },
            subgoals = new[] { "Verify title", "Check links" },
            gates = new[] { new { command = "fixture-test", timeout_seconds = 300, max_retries = 3, attempts = 2, last_exit_code = 1 } },
            last_verdict = "wait", last_reason = "Check draft",
            wait_barrier = status == "active" ? new { type = "until", until_at = Created + 7200, reason = "Scheduled review" } : null
        },
        loop = new
        {
            prompt = "Inspect changes", status, mode = "interval", interval_seconds = 86400.0, current_delay = 86400.0,
            times = 5, until = "", max_ticks = 100, ticks_fired = 2, created_at = Created - 30,
            last_fired_at = Created + 10, next_due_at = Created + 86410, awaiting_response = false, deferred_by_goal = false
        },
        heartbeat = new { prompt = "Check queue", status, interval_seconds = 600, created_at = Created - 40,
            last_fired_at = Created, fire_count = 1 }
    };

    static object Empty => new { goal = (object?)null, loop = (object?)null, heartbeat = (object?)null,
        revision = "", updated_at = Created + 10 };

    static object Reply(object control, bool send = false) => new
    {
        control,
        dispatch = new { type = send ? "send" : "exec", output = send ? null : "Changed", notice = (string?)null,
            message = send ? "private generated prompt" : null, display = send ? "/goal resume" : null },
        goal_resume = send ? "private-round-token" : null
    };

    static Task Push(Peer peer, object control, int seq, string session = "chat") =>
        peer.EventAsync(new { type = "session.control.update", session_id = session, replay_epoch = "epoch", seq,
            payload = new { control } });

    static async Task ReplyRead(Peer peer, object control)
    {
        var call = await peer.RequestAsync("session.control.read");
        Assert.Equal("chat", call.Params.GetProperty("session_id").GetString());
        Assert.Single(call.Params.EnumerateObject());
        await peer.ResultAsync(call, new { control });
    }

    static async Task<GatewayControlSnapshot> Read(Peer peer, GatewayClient client, object cards)
    {
        var task = client.ReadControlAsync("chat", Token);
        await ReplyRead(peer, cards);
        return await task;
    }

    static async Task Ping(Peer peer, GatewayClient client)
    {
        var ping = client.RequestAsync("ping", cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("ping"), new { pong = true });
        Assert.True((await ping).GetProperty("pong").GetBoolean());
    }

    [Theory]
    [InlineData("foreign-profile")]
    [InlineData("foreign-session")]
    [InlineData("duplicate-field")]
    [InlineData("unknown-status")]
    [InlineData("nested-route")]
    [InlineData("gate-output")]
    [InlineData("string-pid")]
    [InlineData("bad-timestamp")]
    [InlineData("wrong-barrier")]
    [InlineData("oversized")]
    [InlineData("too-many")]
    [InlineData("negative")]
    [InlineData("absent-card")]
    [InlineData("empty-revision")]
    [InlineData("invalid-flag")]
    public void MalformedCardsAreUnusableAndDoNotDiscloseTheirContents(string scenario)
    {
        var wire = JsonSerializer.SerializeToNode(new { control = Cards(title: "private message") })!;
        var card = wire["control"]!;
        var goal = card["goal"]!;
        switch (scenario)
        {
            case "foreign-profile": wire["profile_id"] = "other"; break;
            case "foreign-session": wire["session_id"] = "other"; break;
            case "unknown-status": goal["status"] = "gone"; break;
            case "nested-route": card["loop"]!["route"] = "private"; break;
            case "gate-output": goal["gates"]![0]!["last_output_tail"] = "private"; break;
            case "string-pid": goal["wait_barrier"] = new JsonObject { ["type"] = "pid", ["target"] = "7", ["reason"] = "" }; break;
            case "bad-timestamp": card["updated_at"] = 1e99; break;
            case "wrong-barrier": goal["wait_barrier"]!["target"] = 9; break;
            case "oversized": card["heartbeat"]!["prompt"] = new string('x', 65537); break;
            case "too-many": goal["subgoals"] = JsonSerializer.SerializeToNode(Enumerable.Repeat("x", 257)); break;
            case "negative": card["loop"]!["current_delay"] = -1; break;
            case "absent-card": card.AsObject().Remove("heartbeat"); break;
            case "empty-revision": card["revision"] = ""; break;
            case "invalid-flag": card["loop"]!["awaiting_response"] = 1; break;
        }
        string json = wire.ToJsonString();
        if (scenario == "duplicate-field")
            json = json.Replace("\"revision\":", "\"revision\":\"first\",\"revision\":");
        var data = JsonSerializer.Deserialize<JsonElement>(json);
        var error = Assert.Throws<InvalidDataException>(() => GatewayControlWire.Read(data, "chat", "default"));
        Assert.DoesNotContain("private", error.ToString());
    }

    [Fact]
    public void WaitTargetsAndPausedCausesUseTheCurrentStatusAndNeverRouteLoopStopToAHeartbeat()
    {
        var data = JsonSerializer.SerializeToNode(new { control = Cards() })!;
        var card = data["control"]!;
        var goal = card["goal"]!;
        GatewayControlSnapshot Parse() => GatewayControlWire.Read(JsonSerializer.SerializeToElement(data), "chat", "default");
        goal["wait_barrier"] = new JsonObject { ["type"] = "session", ["target"] = "monitor", ["reason"] = "Building" };
        Assert.Equal("monitor", Parse().Goal?.WaitBarrier?.SessionId);
        goal["wait_barrier"] = new JsonObject { ["type"] = "pid", ["target"] = 44, ["reason"] = "" };
        Assert.Equal(44, Parse().Goal?.WaitBarrier?.Pid);
        goal.AsObject().Remove("wait_barrier");
        goal["status"] = "paused";
        goal["last_verdict"] = "blocked";
        goal["paused_reason"] = "waiting on you: Review";
        Assert.Equal("Waiting for you", Parse().Goal?.DisplayStatus);
        goal["paused_reason"] = "judged unachievable";
        Assert.Equal("Blocked", Parse().Goal?.DisplayStatus);
        goal["paused_reason"] = "turn budget exhausted";
        Assert.True(Parse().Goal?.BudgetSpent);
        goal["paused_reason"] = "user-paused";
        Assert.Equal("Paused", Parse().Goal?.DisplayStatus);
        card["loop"]!["mode"] = "self_paced";
        card["loop"]!["status"] = "done";
        var done = Parse();
        Assert.Equal("Self-paced · 1d", done.Loop?.Cadence);
        Assert.False(done.Can(LoopStop));
        Assert.True(done.Can(HeartbeatClear));
        card["heartbeat"] = null;
        Assert.True(Parse().Can(LoopStop));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoveryNeverSendsAWriteAndDoesNotAssumeEveryReadableOwnerAcceptsChanges(bool readable)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        async Task Missing(string method)
        {
            var call = await peer.RequestAsync(method);
            await peer.SendAsync(new { jsonrpc = "2.0", id = call.Id, error = new { code = -32601, message = "unknown_method" } });
        }
        if (readable)
        {
            var initial = await Read(peer, client, Cards());
            Assert.Null(client.SupportsSessionControlActions);
            var task = client.ApplyControlAsync(initial, GoalPause, cancellationToken: Token);
            await ReplyRead(peer, Cards());
            await Missing("session.control");
            await Assert.ThrowsAsync<GatewayRpcException>(() => task);
            Assert.Same(initial, client.CurrentControl("chat"));
            await Assert.ThrowsAsync<NotSupportedException>(() => client.ApplyControlAsync(initial, GoalPause, cancellationToken: Token));
        }
        else
        {
            var task = client.ReadControlAsync("chat", Token);
            await Missing("session.control.read");
            var error = await Assert.ThrowsAsync<GatewayRpcException>(() => task);
            Assert.Equal(-32601, error.Code);
            Assert.Null(client.CurrentControl("chat"));
        }
        Assert.Equal(readable, client.SupportsSessionControls);
        Assert.False(client.SupportsSessionControlActions);
        await Ping(peer, client);
    }

    [Fact]
    public async Task ForeignCopiedAndRemountedSnapshotsAndInvalidArgumentsNeverReachTheOwner()
    {
        await using var server = await TestGateway.StartAsync();
        await using var a = new GatewayClient();
        await using var b = new GatewayClient();
        var first = await server.ConnectAsync(a);
        var second = await server.ConnectAsync(b);
        await first.MountAsync(a);
        await second.MountAsync(b);
        var original = await Read(first, a, Cards());
        var foreign = await Read(second, b, Cards());
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ApplyControlAsync(foreign, GoalPause, cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ApplyControlAsync(original with { }, GoalPause, cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ApplyControlAsync(original, LoopResume, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => a.ApplyControlAsync(original, GoalEdit, " ", cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => a.ApplyControlAsync(original, GoalEdit, "x", 1, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => a.ApplyControlAsync(original, GoalPause, "x", cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => a.ApplyControlAsync(original, SubgoalAdd, new string('x', 8193), cancellationToken: Token));
        foreach (var bad in new int?[] { null, 0, 3 })
            await Assert.ThrowsAsync<ArgumentException>(() => a.ApplyControlAsync(original, SubgoalRemove, index: bad, cancellationToken: Token));
        await first.MountAsync(a);
        Assert.Null(a.CurrentControl("chat"));
        var reopened = await Read(first, a, Cards());
        Assert.NotSame(original, reopened);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ApplyControlAsync(original, GoalPause, cancellationToken: Token));
        await Ping(first, a);
        await Ping(second, b);
    }

    [Fact]
    public async Task FreshReadCatchesOwnerChangesWithAnUnchangedTimestampOrEvenAReusedRevision()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var original = await Read(peer, client, Cards());
        var task = client.ApplyControlAsync(original, SubgoalRemove, index: 1, cancellationToken: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ApplyControlAsync(original, GoalClear, cancellationToken: Token));
        await ReplyRead(peer, Cards(title: "private replacement"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal("private replacement", client.CurrentControl("chat")?.Goal?.Title);
        await Ping(peer, client);
    }

    [Fact]
    public async Task UpdateReceivedDuringPreflightFencesAWriteEvenWhenTheProjectionWorkerIsBusy()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var original = await Read(peer, client, Cards());
        var changed = new TaskCompletionSource<GatewayControlSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Received += ev => { if (ev.Control != null) changed.TrySetResult(ev.Control); };
        object Delta(int seq) => new { type = "message.delta", session_id = "chat", replay_epoch = "epoch", seq,
            payload = new { text = "part" } };
        await peer.EventAsync(Delta(2));
        var gap = await peer.RequestAsync("session.events.since");
        var apply = client.ApplyControlAsync(original, GoalClear, cancellationToken: Token);
        var preflight = await peer.RequestAsync("session.control.read");
        await Push(peer, Cards("changed"), 3);
        await peer.ResultAsync(preflight, new { control = Cards() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => apply.WaitAsync(TimeSpan.FromSeconds(10), Token));
        await peer.ResultAsync(gap, new { replay_epoch = "epoch", latest_seq = 2, events = new[] { Delta(1), Delta(2) } });
        Assert.Equal("changed", (await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token)).Revision);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostOrCancelledActionHasNoAutomaticRetryAndOldReferencesExpireOnReconnect(bool cancel)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var original = await Read(peer, client, Cards());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var apply = client.ApplyControlAsync(original, GoalEdit, "Revised", cancellationToken: stop.Token);
        await ReplyRead(peer, Cards());
        var sent = await peer.RequestAsync("session.control");
        if (cancel)
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply);
            await peer.ResultAsync(sent, Reply(Cards("changed", title: "Revised")));
            await Ping(peer, client);
        }
        else
        {
            peer.Abort();
            var failure = await Assert.ThrowsAsync<IOException>(() => apply);
            Assert.Contains("unconfirmed", failure.Message);
        }
        Assert.Null(client.CurrentControl("chat"));
        var reconnect = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh");
        var replay = await next.RequestAsync("session.events.since");
        await next.ResultAsync(replay, new { replay_epoch = "epoch", truncated = true, snapshot_required = true });
        await next.ReplySnapshotAsync(await next.RequestAsync("session.resume"), sequence: 1);
        await reconnect;
        Assert.Null(client.SupportsSessionControls);
        Assert.Null(client.CurrentControl("chat"));
        var recovered = await Read(next, client, Cards("changed", title: "Revised"));
        Assert.Equal("Revised", recovered.Goal?.Title);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ApplyControlAsync(original, GoalClear, cancellationToken: Token));
        await Ping(next, client);
    }

    [Fact]
    public async Task ForeignCardUpdatesDoNotStartANewTurnOrDismissAPendingApproval()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var mount = await peer.MountAsync(client, prompts:
            [new { prompt_id = "initial", execution_generation = 1, kind = "approval", choices = new[] { "once", "deny" }, command = "inspect" }]);
        var prompt = Assert.Single(mount.Prompts);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        await peer.EventAsync(new
        {
            type = "session.control.update", session_id = "chat", replay_epoch = "epoch", seq = 1,
            execution_generation = 500, profile_id = "other", payload = new { control = Cards("foreign") }
        });
        await peer.EventAsync(new
        {
            type = "session.control.update", session_id = "chat", replay_epoch = "other-epoch", seq = 500,
            profile_id = "other", payload = new { control = Cards("foreign") }
        });
        await Push(peer, Cards("valid"), 2);
        var update = await events.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal("valid", update.Control?.Revision);
        var deny = client.RespondAsync(prompt, "deny", Token);
        var request = await peer.RequestAsync("approval.respond");
        Assert.Equal(1, request.Params.GetProperty("execution_generation").GetInt64());
        Assert.Equal("initial", request.Params.GetProperty("prompt_id").GetString());
        Assert.Equal("deny", request.Params.GetProperty("choice").GetString());
        await peer.ResultAsync(request, new { status = "resolved", prompt_id = "initial" });
        await deny;
        Assert.False(events.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ReplayedCardsReplaceTheVisibleStateAndInvalidateAnOlderEditor()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var original = await Read(peer, client, Cards());
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var delta = new { type = "message.delta", session_id = "chat", replay_epoch = "epoch", seq = 2,
            payload = new { text = "next" } };
        await peer.EventAsync(delta);
        var gap = await peer.RequestAsync("session.events.since");
        var changed = new { type = "session.control.update", session_id = "chat", replay_epoch = "epoch", seq = 1,
            payload = new { control = Cards("replacement") } };
        await peer.ResultAsync(gap, new { replay_epoch = "epoch", latest_seq = 2, events = new object[] { changed, delta } });
        var card = await events.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(card.Replayed);
        Assert.Equal("replacement", card.Control?.Revision);
        Assert.Same(card.Control, client.CurrentControl("chat"));
        Assert.Equal("next", (await events.Reader.ReadAsync(Token)).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ApplyControlAsync(original, GoalClear, cancellationToken: Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("profile")]
    [InlineData("dispatch")]
    [InlineData("gate-output")]
    public async Task InvalidMutationRepliesRequireAFreshReadAndNeverTriggerAnImplicitRetry(string problem)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var original = await Read(peer, client, Cards());
        var apply = client.ApplyControlAsync(original, GoalPause, cancellationToken: Token);
        await ReplyRead(peer, Cards());
        var sent = await peer.RequestAsync("session.control");
        var reply = JsonSerializer.SerializeToNode(Reply(Cards("changed", "paused", "private text")))!;
        switch (problem)
        {
            case "session": reply["session_id"] = "other"; break;
            case "profile": reply["profile_id"] = "other"; break;
            case "dispatch": reply["dispatch"]!["type"] = "unsupported"; break;
            case "gate-output": reply["control"]!["goal"]!["gates"]![0]!["last_output_tail"] = "private"; break;
        }
        await peer.ResultAsync(sent, reply);
        var error = await Assert.ThrowsAsync<IOException>(() => apply);
        Assert.Contains("unconfirmed", error.Message);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Null(client.CurrentControl("chat"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ApplyControlAsync(original, GoalPause, cancellationToken: Token));
        await Ping(peer, client);
        var refreshed = await Read(peer, client, Cards("changed", "paused"));
        Assert.Equal("Paused", refreshed.Goal?.DisplayStatus);
    }

    [Fact]
    public async Task OwnerProjectionIncludesOnlyTheDisplayedCardsAndALateReadCannotUndoALiveClear()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        Assert.Null(client.SupportsSessionControls);
        Assert.Null(client.SupportsSessionControlActions);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadControlAsync("chat", Token));
        await peer.MountAsync(client);
        var initial = await Read(peer, client, Cards());
        Assert.True(client.SupportsSessionControls);
        Assert.Null(client.SupportsSessionControlActions);
        Assert.False(initial.IsEmpty);
        Assert.Equal("chat", initial.SessionId);
        var goal = Assert.IsType<GatewayGoal>(initial.Goal);
        Assert.Equal("Waiting", goal.DisplayStatus);
        Assert.Equal(Created + 7200, goal.WaitBarrier?.UntilAt);
        Assert.Equal("Reviewed", goal.Contract.Verification);
        Assert.Equal(new GatewayGoalGate("fixture-test", 300, 3, 2, 1), Assert.Single(goal.Gates));
        Assert.Equal(["Verify title", "Check links"], goal.Subgoals);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)goal.Subgoals)[0] = "changed");
        Assert.Equal("Every 1d", initial.Loop?.Cadence);
        Assert.Equal("Every 10m", initial.Heartbeat?.Cadence);
        Assert.Same(initial, await Read(peer, client, Cards()));

        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var delayed = client.ReadControlAsync("chat", Token);
        var old = await peer.RequestAsync("session.control.read");
        await Push(peer, Cards("foreign"), 1, "other");
        await Push(peer, Cards("replacement"), 1);
        await Push(peer, Cards("duplicate"), 1);
        await Push(peer, Empty, 2);
        var first = await events.Reader.ReadAsync(Token);
        Assert.Equal("replacement", first.Control?.Revision);
        var clear = Assert.IsType<GatewayControlSnapshot>((await events.Reader.ReadAsync(Token)).Control);
        Assert.True(clear.IsEmpty);
        Assert.Equal("", clear.Revision);
        Assert.Equal(Created + 10, clear.UpdatedAt);
        await peer.ResultAsync(old, new { control = Cards() });
        Assert.Same(clear, await delayed);
        Assert.Same(clear, client.CurrentControl("chat"));
        Assert.Null(client.CurrentControl("other"));
        Assert.False(events.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(GoalEdit, "goal.edit", "New objective")]
    [InlineData(GoalPause, "goal.pause")]
    [InlineData(GoalResume, "goal.resume")]
    [InlineData(GoalClear, "goal.clear")]
    [InlineData(GoalUnwait, "goal.unwait")]
    [InlineData(SubgoalAdd, "subgoal.add", "Add this")]
    [InlineData(SubgoalRemove, "subgoal.remove", null, 2)]
    [InlineData(SubgoalClear, "subgoal.clear")]
    [InlineData(LoopPause, "loop.pause")]
    [InlineData(LoopResume, "loop.resume")]
    [InlineData(LoopStop, "loop.stop")]
    [InlineData(HeartbeatPause, "heartbeat.pause")]
    [InlineData(HeartbeatResume, "heartbeat.resume")]
    [InlineData(HeartbeatClear, "heartbeat.clear")]
    public async Task EveryOperatorActionIsGuardedAndSentExactlyOnce(GatewayControlAction action, string expected,
        string? text = null, int? index = null)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var cards = Cards(status: action is GoalResume or LoopResume or HeartbeatResume ? "paused" : "active");
        var current = await Read(peer, client, cards);
        Assert.True(current.Can(action));
        var apply = client.ApplyControlAsync(current, action, text, index, Token);
        await ReplyRead(peer, cards);
        var mutation = await peer.RequestAsync("session.control");
        Assert.Equal(3, mutation.Params.EnumerateObject().Count());
        Assert.Equal("chat", mutation.Params.GetProperty("session_id").GetString());
        Assert.Equal(expected, mutation.Params.GetProperty("action").GetString());
        var args = mutation.Params.GetProperty("args");
        if (text != null)
        {
            Assert.Equal(3, args.EnumerateObject().Count());
            Assert.Equal(text, args.GetProperty("text").GetString());
            Assert.Equal(Title, args.GetProperty("expected_title").GetString());
            Assert.Equal(Created, args.GetProperty("expected_created_at").GetDouble());
        }
        else if (index != null)
        {
            Assert.Single(args.EnumerateObject());
            Assert.Equal(index, args.GetProperty("index").GetInt32());
        }
        else Assert.Empty(args.EnumerateObject());

        var updated = Cards("new");
        await Push(peer, updated, 1);
        await peer.ResultAsync(mutation, Reply(updated, action == GoalResume));
        var result = await apply;
        Assert.True(client.SupportsSessionControlActions);
        Assert.Equal("new", result.Control.Revision);
        Assert.Same(result.Control, client.CurrentControl("chat"));
        if (action == GoalResume)
        {
            Assert.Equal("send", result.Dispatch.Type);
            Assert.Equal("/goal resume", result.Dispatch.Display);
            Assert.Equal("private generated prompt", result.Dispatch.Message);
            Assert.Equal("private-round-token", result.Dispatch.GoalResume);
            Assert.DoesNotContain("private", JsonSerializer.Serialize(result) + result);
        }
        else Assert.Equal("exec", result.Dispatch.Type);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ApplyControlAsync(current, action, text, index, Token));
        await Ping(peer, client);
    }
}
