using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class SubagentTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static object Row(string id = "alpha", string? parent = null, int tools = 1, bool steer = true) => new
    {
        subagent_id = id, parent_id = parent, depth = parent == null ? 0 : 1, goal = "Check the report",
        delegation_id = "batch", task_index = 0, model = "local", started_at = 1798777434.6193202,
        status = "running", tool_count = tools, last_tool = "read_file", accepting_steer = steer, child_session_id = "stored-" + id
    };

    static async Task Roster(Peer peer, params object[] rows)
    {
        var request = await peer.RequestAsync("subagent.list");
        Assert.Equal("chat", Assert.Single(request.Params.EnumerateObject()).Value.GetString());
        Assert.Equal("chat", request.Params.GetProperty("session_id").GetString());
        await peer.ResultAsync(request, new { subagents = rows });
    }

    static async Task<GatewaySubagent> Select(Peer peer, GatewayClient client)
    {
        var read = client.ListSubagentsAsync("chat", Token);
        await Roster(peer, Row());
        return Assert.Single((await read).Subagents);
    }

    static async Task Ping(Peer peer, GatewayClient client)
    {
        var task = client.RequestAsync("ping", cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("ping"), new { pong = true });
        Assert.True((await task).Flag("pong"));
    }

    [Fact]
    public async Task SummaryMountReadsLiveChildrenDurableFailuresAndSettledTaskStatusesOnly()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        Assert.Null(client.SupportsSubagents);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListSubagentsAsync("chat", Token));
        var mount = client.ResumeSummaryAsync("chat", Token);
        var resume = await peer.RequestAsync("session.resume");
        Assert.True(resume.Params.Flag("omit_messages"));
        await peer.ReplySnapshotAsync(resume);
        Assert.Empty((await mount).Messages);
        var read = client.ListSubagentsAsync("chat", Token);
        await peer.ResultAsync(await peer.RequestAsync("subagent.list"), new
        {
            subagents = new object[] { Row(), Row("nested", "alpha"), new
            {
                subagent_id = "waiting", status = "queued", started_at = (double?)null, accepting_steer = false
            } },
            delegations = new[] { new
            {
                delegation_id = "settled", task_index = 2, status = "error", goal = "test", error = "tool failed",
                dispatched_at = 1720000000.5, completed_at = 1720000001, private_route = "do not log"
            } },
            outcomes = new object[] { new { delegation_id = "settled", task_index = 1, status = "completed" },
                new { delegation_id = "settled", task_index = 2, status = "error", subagent_id = "old", child_session_id = "stored-old" } }
        });
        var result = await read;
        Assert.True(client.SupportsSubagents);
        Assert.Equal("chat", result.SessionId);
        Assert.Equal(3, result.Subagents.Count);
        var child = result.Subagents[0];
        Assert.Equal("stored-alpha", child.ChildSessionId);
        Assert.True(child.CanSteer);
        Assert.True(child.CanInterrupt);
        Assert.Equal(1798777434619L, child.StartedAt?.ToUnixTimeMilliseconds());
        Assert.Equal("read_file", child.LastTool);
        Assert.Equal(1, result.Subagents[1].Depth);
        Assert.Equal("alpha", result.Subagents[1].ParentId);
        Assert.True(result.Subagents[2].CanInterrupt);
        Assert.False(result.Subagents[2].CanSteer);
        Assert.Null(result.Subagents[2].StartedAt);
        var failure = Assert.Single(result.Delegations);
        Assert.Equal("tool failed", failure.Error);
        Assert.Equal("test", failure.Goal);
        Assert.Equal(1720000000500L, failure.DispatchedAt?.ToUnixTimeMilliseconds());
        Assert.Equal([1, 2], result.Outcomes.Select(item => item.TaskIndex));
        Assert.Null(result.Outcomes[0].SubagentId);
        Assert.Equal("old", result.Outcomes[1].SubagentId);
        Assert.DoesNotContain("do not log", JsonSerializer.Serialize(result));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(-32601, "unknown_method", false)]
    [InlineData(4001, "unsupported_projection", null)]
    [InlineData(4001, "permission_denied", null)]
    public async Task SessionScopedRefusalDoesNotDisableOtherChats(int code, string message, bool? expected)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var task = client.ListSubagentsAsync("chat", Token);
        var request = await peer.RequestAsync("subagent.list");
        await peer.SendAsync(new { jsonrpc = "2.0", id = request.Id, error = new { code, message } });
        Assert.Equal(message, (await Assert.ThrowsAsync<GatewayRpcException>(() => task)).Message);
        Assert.Equal(expected, client.SupportsSubagents);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ControlsRelistBeforeSendingAndDistinguishQueuedFromRejectedAndFoundFromAbsent(bool native, bool accepted)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var connecting = client.ConnectAsync(server.Endpoint, "test", Token);
        var peer = await server.HandshakeAsync("test", subagents: native);
        await connecting;
        Assert.Equal(native ? true : (bool?)null, client.SupportsSubagents);
        await peer.MountAsync(client);
        var selected = await Select(peer, client);
        const string text = "New direction 👋";
        var steer = client.SteerSubagentAsync(selected, text, Token);
        await Roster(peer, Row(tools: 2));
        var call = await peer.RequestAsync("subagent.steer");
        Assert.Equal(native ? 5 : 3, call.Params.EnumerateObject().Count());
        Assert.Equal("chat", call.Params.String("session_id"));
        Assert.Equal("alpha", call.Params.String("subagent_id"));
        Assert.Equal(text, call.Params.String("text"));
        if (native)
        {
            Assert.True(Guid.TryParseExact(call.Params.String("request_id"), "N", out _));
            Assert.Equal(1L, call.Params.Long("execution_generation"));
        }
        await peer.ResultAsync(call, new { subagent_id = "alpha", status = accepted ? "queued" : "rejected", text });
        Assert.Equal(new GatewaySubagentSteer("alpha", accepted), await steer);
        var stop = client.InterruptSubagentAsync(selected, Token);
        await Roster(peer, Row(steer: false));
        var interrupt = await peer.RequestAsync("subagent.interrupt");
        Assert.Equal(native ? 3 : 2, interrupt.Params.EnumerateObject().Count());
        Assert.Equal("chat", interrupt.Params.String("session_id"));
        Assert.Equal("alpha", interrupt.Params.String("subagent_id"));
        if (native) Assert.Equal(1L, interrupt.Params.Long("execution_generation"));
        await peer.ResultAsync(interrupt, new { subagent_id = "alpha", found = accepted });
        Assert.Equal(new GatewaySubagentInterrupt("alpha", accepted), await stop);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("successor")]
    [InlineData("closed")]
    [InlineData("start")]
    [InlineData("parent")]
    [InlineData("task")]
    [InlineData("child")]
    [InlineData("delegation")]
    [InlineData("goal")]
    public async Task ChangedOrRetiredSelectionsCannotReceiveControl(string change)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var selected = await Select(peer, client);
        var request = client.SteerSubagentAsync(selected, "private steer", Token);
        var row = JsonSerializer.SerializeToNode(Row())!;
        switch (change)
        {
            case "successor": row["subagent_id"] = "new"; break;
            case "closed": row["accepting_steer"] = false; break;
            case "start": row["started_at"] = 1798777434.6193206; break;
            case "parent": row["parent_id"] = "different"; break;
            case "task": row["task_index"] = 2; break;
            case "child": row["child_session_id"] = "new-child"; break;
            case "delegation": row["delegation_id"] = "replacement"; break;
            case "goal": row["goal"] = "other goal"; break;
        }
        await Roster(peer, change == "missing" ? [] : [row]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => request);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("status")]
    [InlineData("text")]
    [InlineData("found")]
    public async Task AcknowledgementsMustMatchTheChildAndExactSteeringInput(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var child = await Select(peer, client);
        Task request = fault == "found" ? client.InterruptSubagentAsync(child, Token)
            : client.SteerSubagentAsync(child, "private text", Token);
        await Roster(peer, Row());
        var control = await peer.RequestAsync(fault == "found" ? "subagent.interrupt" : "subagent.steer");
        await peer.ResultAsync(control, new
        {
            subagent_id = fault == "foreign" ? "other" : "alpha", status = fault == "status" ? "delivered" : "queued",
            text = fault == "text" ? "mismatch" : "private text", found = "true"
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => request);
        Assert.DoesNotContain("private", error.Message);
        await Ping(peer, client);
    }

    [Fact]
    public async Task ControlsRejectInvalidTextAndExpiredOrForeignMountsBeforeSendingAnything()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        await using var second = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var other = await server.ConnectAsync(second);
        await peer.MountAsync(client);
        await other.MountAsync(second);
        var child = await Select(peer, client);
        foreach (var text in new[] { " ", "no\0", new string('x', 4001), new string('界', 3000) })
            await Assert.ThrowsAsync<ArgumentException>(() => client.SteerSubagentAsync(child, text, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.InterruptSubagentAsync(child, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.ReadSubagentTailAsync(child, Token));
        await Ping(other, second);
        await peer.MountAsync(client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SteerSubagentAsync(child, "old", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.InterruptSubagentAsync(child, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadSubagentTailAsync(child, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task ADisconnectAfterSendingSteeringNeverResendsOrRetargetsTheInput()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var child = await Select(peer, client);
        var steer = client.SteerSubagentAsync(child, "only once", Token);
        await Roster(peer, Row());
        await peer.RequestAsync("subagent.steer");
        peer.Abort();
        await Assert.ThrowsAsync<IOException>(() => steer);
        var reconnect = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh");
        await next.ResultAsync(await next.RequestAsync("session.events.since"), new
        {
            latest_seq = 0, events = Array.Empty<object>(), replay_epoch = "epoch"
        });
        await next.ReplySnapshotAsync(await next.RequestAsync("session.resume"));
        await reconnect;
        Assert.Null(client.SupportsSubagents);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.InterruptSubagentAsync(child, Token));
        await Ping(next, client);
    }

    static object Page(object[] rows, string? cursor = "first", string child = "alpha", string? stored = "stored-alpha",
        bool reset = true, bool available = true, bool running = true) => new
    {
        session_id = "chat", subagent_id = child, child_session_id = stored, rows, available, running,
        next_cursor = cursor, reset
    };

    static async Task<GatewaySubagentTranscript> Read(Peer peer, GatewayClient client, object reply,
        GatewaySubagentCursor? cursor = null)
    {
        var request = client.ReadSubagentTranscriptAsync("chat", "alpha", cursor, 5, Token);
        var call = await peer.RequestAsync("session.transcript");
        Assert.Equal("chat", call.Params.String("session_id"));
        Assert.Equal("alpha", call.Params.String("subagent_id"));
        Assert.Equal("oldest", call.Params.String("order"));
        Assert.Equal(5, call.Params.Long("limit"));
        Assert.Equal(cursor?.Value, call.Params.String("cursor"));
        Assert.False(call.Params.TryGetProperty("inline_images", out _));
        await peer.ResultAsync(call, reply);
        return await request;
    }

    [Fact]
    public async Task ChildPagesPollUntilEmptyAndReplaceTheViewAfterCompactionOrLossOfAccess()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var first = await Read(peer, client, Page([
            new { row_kind = "message", role = "system", row_id = 1, text = "internal prompt" },
            new { row_kind = "message", role = "user", row_id = 4, text = "live goal" },
            new { row_kind = "message", role = "assistant", row_id = 5, text = "live step one" },
            new { row_kind = "message", role = "tool", row_id = 6, context = "result", truncated = true },
            new { row_kind = "message", role = "user", row_id = 7, text = "secret", display_kind = "hidden" }
        ]));
        Assert.True(first.Available && first.Running && first.Reset);
        Assert.Equal(["live goal", "live step one", "result"], first.Messages.Select(m => m.Content));
        Assert.Equal(6L, Assert.Single(first.PreviewSequences));
        Assert.NotNull(first.NextCursor);
        var next = await Read(peer, client, Page([
            new { row_kind = "message", role = "assistant", row_id = 14, text = "live step two" }
        ], cursor: "second", reset: false), first.NextCursor);
        Assert.Equal(14L, Assert.Single(next.Messages).Sequence);
        Assert.False(next.Reset);
        var poll = await Read(peer, client, Page([], cursor: "second", reset: false), next.NextCursor);
        Assert.False(poll.Reset);
        Assert.Empty(poll.Messages);
        Assert.NotNull(poll.NextCursor);
        var rotated = await Read(peer, client, Page([
            new { row_kind = "compaction", role = "system", row_id = 15, text = "summary" },
            new { row_kind = "message", role = "assistant", row_id = 16, text = "done" }
        ], cursor: "third", stored: "rotated", running: false), poll.NextCursor);
        Assert.Equal(["summary", "done"], rotated.Messages.Select(m => m.Content));
        Assert.True(rotated.Reset && rotated.Available);
        Assert.False(rotated.Running);
        Assert.Equal("rotated", rotated.ChildSessionId);
        var unavailable = await Read(peer, client, Page([], cursor: null, stored: null, running: false,
            available: false), rotated.NextCursor);
        Assert.True(unavailable.Reset);
        Assert.False(unavailable.Available);
        Assert.Empty(unavailable.Messages);
        Assert.Null(unavailable.NextCursor);
        await Ping(peer, client);
    }

    [Fact]
    public async Task ChildCursorsCannotCrossSiblingsParentSessionsOrMounts()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var page = await Read(peer, client, Page([]));
        var cursor = page.NextCursor!;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadSubagentTranscriptAsync("chat", "beta", cursor, 5, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadSubagentTranscriptAsync("other", "alpha", cursor, 5, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.ReadSubagentTranscriptAsync("chat", "alpha", cursor, 501, Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ReadSubagentTranscriptAsync("chat", "bad\nchild", cursor, 5, Token));
        await peer.MountAsync(client);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReadSubagentTranscriptAsync("chat", "alpha", cursor, 5, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("foreign-session")]
    [InlineData("profile")]
    [InlineData("child")]
    [InlineData("stored")]
    [InlineData("shape")]
    [InlineData("inconsistent")]
    [InlineData("bad-cursor")]
    [InlineData("repeated")]
    [InlineData("unsupported")]
    public async Task MalformedOrMisdirectedTranscriptNeverFallsBackToParentOrTail(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var first = await Read(peer, client, Page([]));
        var data = JsonSerializer.SerializeToNode(Page([
            new { row_kind = "message", role = "user", row_id = 1, text = "private" }
        ], cursor: "next", reset: false))!;
        switch (fault)
        {
            case "foreign-session": data["session_id"] = "other"; break;
            case "profile": data["profile_id"] = "other"; break;
            case "child": data["subagent_id"] = "beta"; break;
            case "stored": data["child_session_id"] = "other"; break;
            case "shape": data["rows"] = 42; break;
            case "inconsistent": data["available"] = false; break;
            case "bad-cursor": data["next_cursor"] = null; break;
            case "repeated": data["next_cursor"] = "first"; break;
            case "unsupported": data.AsObject().Remove("subagent_id"); break;
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Read(peer, client, data, first.NextCursor));
        Assert.DoesNotContain("private", error.Message);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("available")]
    [InlineData("empty")]
    [InlineData("foreign")]
    [InlineData("oversized")]
    [InlineData("unavailable-text")]
    public async Task TailReadsAreExplicitBoundedAndChildScoped(string kind)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var child = await Select(peer, client);
        var request = client.ReadSubagentTailAsync(child, Token);
        var call = await peer.RequestAsync("subagent.tail");
        Assert.Equal(2, call.Params.EnumerateObject().Count());
        Assert.Equal("chat", call.Params.String("session_id"));
        Assert.Equal("alpha", call.Params.String("subagent_id"));
        string text = kind switch { "empty" => "", "oversized" => new string('界', 5500), _ => "private text" };
        await peer.ResultAsync(call, new { subagent_id = kind == "foreign" ? "other" : "alpha",
            available = kind is not ("empty" or "unavailable-text"), text, truncated = kind == "available" });
        if (kind is "available" or "empty")
        {
            var tail = await request;
            Assert.Equal(new GatewaySubagentTail("alpha", kind == "available", text, kind == "available"), tail);
            Assert.DoesNotContain("private", tail.ToString());
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => request);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("id")]
    [InlineData("foreign")]
    [InlineData("generation")]
    [InlineData("duplicate")]
    [InlineData("started")]
    [InlineData("flag")]
    [InlineData("count")]
    [InlineData("index")]
    [InlineData("too-many")]
    public async Task InvalidOrMisdirectedRostersNeverAuthorizeChildSelection(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var task = client.ListSubagentsAsync("chat", Token);
        var row = JsonSerializer.SerializeToNode(Row())!;
        var data = new JsonObject { ["subagents"] = new JsonArray(row) };
        switch (fault)
        {
            case "empty": data.Remove("subagents"); break;
            case "id": row["subagent_id"] = "bad\nid"; break;
            case "foreign": data["session_id"] = "other"; break;
            case "generation": row["execution_generation"] = 2; break;
            case "duplicate": data["subagents"]!.AsArray().Add(row.DeepClone()); break;
            case "started": row["started_at"] = 1e99; break;
            case "flag": row["accepting_steer"] = "true"; break;
            case "count": row["tool_count"] = -1; break;
            case "index": data["outcomes"] = new JsonArray(new JsonObject { ["delegation_id"] = "x", ["status"] = "ok" }); break;
            case "too-many": data["subagents"] = JsonSerializer.SerializeToNode(Enumerable.Range(0, 1025)
                .Select(i => new { subagent_id = "child-" + i })); break;
        }
        await peer.ResultAsync(await peer.RequestAsync("subagent.list"), data);
        await Assert.ThrowsAsync<InvalidDataException>(() => task);
        Assert.Null(client.SupportsSubagents);
        await Ping(peer, client);
    }

    [Fact]
    public async Task CancellingThePreflightCannotStartAQueuedMutationLater()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var child = await Select(peer, client);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var request = client.SteerSubagentAsync(child, "withheld", cancel.Token);
        var list = await peer.RequestAsync("subagent.list");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await peer.ResultAsync(list, new { subagents = new[] { Row() } });
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("message.start")]
    [InlineData("subagent.complete")]
    [InlineData("subagent.start")]
    public async Task AReplacementObservedDuringPreflightPreventsAWireWriteEvenWhenEventProjectionIsBlocked(string transition)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var child = await Select(peer, client);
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
            await peer.EventAsync(new { type = "message.delta", session_id = "chat", replay_epoch = "epoch", seq = 1,
                execution_generation = 1, payload = new { text = "parent" } });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            var steer = client.SteerSubagentAsync(child, "withheld", Token);
            var list = await peer.RequestAsync("subagent.list");
            await peer.EventAsync(new { type = transition, session_id = "chat", replay_epoch = "epoch", seq = 2,
                execution_generation = transition == "message.start" ? 2 : 1, payload = new { subagent_id = "alpha" } });
            await peer.ResultAsync(list, new { subagents = new[] { Row() } });
            await Assert.ThrowsAsync<InvalidOperationException>(() => steer.WaitAsync(TimeSpan.FromSeconds(10), Token));
            await Ping(peer, client);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ChildLifecycleNeverAdvancesParentGenerationClearsItsApprovalOrContributesChatText()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var mounted = await peer.MountAsync(client, prompts:
            [new { prompt_id = "ask", execution_generation = 1, kind = "approval", choices = new[] { "once", "deny" }, command = "inspect" }]);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        await peer.EventAsync(new { type = "subagent.start", session_id = "chat", replay_epoch = "epoch", seq = 1,
            execution_generation = 7, payload = new { subagent_id = "other" } });
        await peer.EventAsync(new { type = "subagent.tool", session_id = "chat", replay_epoch = "epoch", seq = 2,
            execution_generation = 1, payload = new { subagent_id = "other", profile_id = "foreign" } });
        await peer.EventAsync(new { type = "subagent.complete", session_id = "chat", replay_epoch = "epoch", seq = 3,
            execution_generation = 1, payload = new { subagent_id = "other", execution_generation = 2 } });
        await peer.EventAsync(new { type = "subagent.start", payload = new { subagent_id = "other" } });
        await peer.EventAsync(new { type = "subagent.tool", session_id = "chat", replay_epoch = "epoch", seq = 4,
            execution_generation = 1, payload = new { subagent_id = "alpha", child_session_id = "child", goal = "report",
                tool_name = "read_file", tool_count = 1, depth = 2, task_index = 0, text = "child-only" } });
        // Once the parent has stopped generating, main may omit execution_generation entirely.
        await peer.EventAsync(new { type = "subagent.complete", session_id = "chat", replay_epoch = "epoch", seq = 5,
            payload = new { subagent_id = "alpha", status = "completed", summary = "child done" } });
        await peer.EventAsync(new { type = "message.delta", session_id = "chat", replay_epoch = "epoch", seq = 6,
            execution_generation = 1, payload = new { text = "parent" } });
        var first = await events.Reader.ReadAsync(Token);
        Assert.Equal("", first.Text);
        Assert.Equal("subagent.tool", first.Subagent?.Kind);
        Assert.Equal("alpha", first.Subagent?.SubagentId);
        Assert.Equal("read_file", first.Subagent?.ToolName);
        var final = await events.Reader.ReadAsync(Token);
        Assert.Equal("child done", final.Subagent?.Summary);
        Assert.Equal("completed", final.Subagent?.Status);
        Assert.Equal("parent", (await events.Reader.ReadAsync(Token)).Text);
        var answer = client.RespondAsync(Assert.Single(mounted.Prompts), "once", Token);
        var call = await peer.RequestAsync("approval.respond");
        Assert.Equal(1L, call.Params.Long("execution_generation"));
        await peer.ResultAsync(call, new { status = "resolved", prompt_id = "ask" });
        await answer;
        await Ping(peer, client);
    }
}
