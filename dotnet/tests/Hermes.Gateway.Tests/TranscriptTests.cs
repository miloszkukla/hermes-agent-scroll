using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class TranscriptTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task<Peer> Connect(TestGateway server, GatewayClient client)
    {
        var connect = client.ConnectAsync(server.Endpoint, "paging", Token);
        var peer = await server.HandshakeAsync("paging", transcriptPaging: true);
        await connect;
        return peer;
    }

    static async Task Resume(Peer peer, string? anchor = null, int sequence = 0, bool running = false,
        string? partial = null, string id = "chat", string? requested = null, int generation = 1, string epoch = "epoch")
    {
        var call = await peer.RequestAsync("session.resume");
        Assert.Equal(requested ?? id, call.Params.GetProperty("session_id").GetString());
        Assert.Equal("desktop", call.Params.GetProperty("source").GetString());
        Assert.True(call.Params.GetProperty("omit_messages").GetBoolean());
        await peer.ResultAsync(call, new
        {
            session_id = id, stored_session_id = id, subscription_id = "sub", replay_epoch = epoch,
            last_sequence = sequence, execution_generation = generation, revision = 5, running,
            messages_omitted = true, message_count = 1, messages = Array.Empty<object>(),
            transcript_cursor = anchor, partial_assistant = partial,
            info = new { title = "A conversation", profile_id = "default" }
        });
    }

    static object Row(int sequence, string? text = null) =>
        new { row_kind = "message", row_id = sequence, role = "assistant", text = text ?? $"row {sequence}" };

    static async Task<Request> Latest(Peer peer, string? cursor = null, int limit = 3, string id = "chat")
    {
        var call = await peer.RequestAsync("session.transcript");
        Assert.Equal(id, call.Params.GetProperty("session_id").GetString());
        Assert.Equal("latest", call.Params.GetProperty("order").GetString());
        Assert.Equal(limit, call.Params.GetProperty("limit").GetInt32());
        Assert.Equal(cursor != null, call.Params.TryGetProperty("cursor", out var value));
        if (cursor != null) Assert.Equal(cursor, value.GetString());
        Assert.Equal(cursor == null ? 3 : 4, call.Params.EnumerateObject().Count());
        return call;
    }

    static Task Reply(Peer peer, Request call, object[] rows, string? next = null, bool reset = false, string id = "chat") =>
        peer.ResultAsync(call, new { session_id = id, reset, rows, next_cursor = next });

    static async Task<GatewaySnapshot> Mount(Peer peer, GatewayClient client, bool running = false)
    {
        var resume = client.ResumeRecentAsync("chat", 3, Token);
        await Resume(peer, running: running);
        await Reply(peer, await Latest(peer), [Row(52), Row(53), Row(54)], "older", reset: true);
        return await resume;
    }

    static async Task Ping(Peer peer, GatewayClient client)
    {
        var ping = client.RequestAsync("ping", cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("ping"), new { pong = true });
        Assert.True((await ping).GetProperty("pong").GetBoolean());
    }

    [Fact]
    public async Task LatestReadsFollowTheMountedOwnerAndRespectToolGroupsCompactionAndDisplayIdentity()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var request = client.ResumeRecentAsync("stored-tip", 3, Token);
        await Resume(peer, requested: "stored-tip");
        await Reply(peer, await Latest(peer),
        [
            new { row_kind = "message", role = "user", row_id = 200, text = "report", display_metadata = new { submission_id = "confirmed" } },
            Row(201, "Inspecting"),
            new { row_kind = "message", role = "tool", name = "read_file", context = "example.md", tool_call_id = "call" },
            new { row_kind = "message", role = "assistant", row_id = 203, text = "partial preview", truncated = true }
        ], "older-token", reset: true);
        var chat = await request;
        Assert.Equal("chat", chat.Id);
        Assert.Equal([200L, 201L, 0L, 203L], chat.Messages.Select(m => m.Sequence));
        Assert.Equal("confirmed", chat.SubmissionIds[200]);
        Assert.Equal("example.md", chat.Messages[2].Content);
        Assert.Equal("read_file", chat.Messages[2].ToolName);
        Assert.Equal(203, Assert.Single(chat.PreviewSequences));
        var cursor = Assert.IsType<GatewayTranscriptCursor>(chat.OlderCursor);
        Assert.DoesNotContain("older-token", JsonSerializer.Serialize(chat) + cursor);
        var earlier = client.ReadOlderAsync(cursor, Token);
        await Reply(peer, await Latest(peer, "older-token"),
        [
            new { row_kind = "message", role = "user", row_id = 1, text = "private", display_kind = "hidden" },
            new { row_kind = "message", role = "user", row_id = 2, text = "first", display_metadata = new { submission_id = "first-input" } },
            new { row_kind = "compaction", role = "system", row_id = 210, compacted_messages = 42, text = "Summary" }
        ]);
        var page = await earlier;
        Assert.Equal(chat.Id, page.SessionId);
        Assert.False(page.Reset);
        Assert.Equal(["first", "Summary"], page.Messages.Select(m => m.Content));
        Assert.Equal("first-input", page.SubmissionIds[2]);
        Assert.Null(page.OlderCursor);
        Assert.Empty(page.PreviewSequences);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadOlderAsync(cursor, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task APrependDoesNotBlockTheLiveStreamAndACancelledReadCanBeRetried()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var start = client.ResumeRecentAsync("chat", 3, Token);
        await Resume(peer, "native-edge", 8, running: true, partial: "First");
        var initial = await Latest(peer, "native-edge");
        await peer.EventAsync(Delta(9, " second"));
        await Reply(peer, initial, [Row(5)], "earlier");
        var chat = await start;
        Assert.Equal("First", chat.PartialAssistant);
        Assert.Single(chat.Messages);
        Assert.Equal(" second", (await Next(events)).Text);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var older = chat.OlderCursor!;
        var loading = client.ReadOlderAsync(older, cancel.Token);
        var delayed = await Latest(peer, "earlier");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadOlderAsync(older, Token));
        await peer.EventAsync(Delta(10, " third"));
        Assert.Equal(" third", (await Next(events)).Text);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        await Reply(peer, delayed, [Row(999)], "abandoned");
        var retry = client.ReadOlderAsync(older, Token);
        await Reply(peer, await Latest(peer, "earlier"), [Row(4)]);
        Assert.Equal(4, Assert.Single((await retry).Messages).Sequence);
        await Ping(peer, client);
    }

    static object Delta(int sequence, string text) => new
    {
        type = "message.delta", session_id = "chat", seq = sequence, replay_epoch = "epoch",
        execution_generation = 1, payload = new { text }
    };

    static Task<GatewayEvent> Next(Channel<GatewayEvent> events) =>
        events.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);

    [Fact]
    public async Task DeniedReadsDoNotStartAFullDownloadOrApplyAnUnverifiedSnapshot()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var calls = 0;
        var open = client.ResumeRecentAsync("chat", 3, Token, _ => calls++);
        await Resume(peer);
        var initial = await Latest(peer);
        await peer.SendAsync(new { jsonrpc = "2.0", id = initial.Id, error = new { code = 4001, message = "permission_denied" } });
        await Assert.ThrowsAsync<GatewayRpcException>(() => open);
        Assert.Equal(0, calls);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("paged")]
    [InlineData("legacy")]
    [InlineData("unsupported")]
    [InlineData("reset")]
    public async Task TheCompletedSnapshotIsEnqueuedExactlyOnceBeforeAnyLiveFramesEvenOnARedirect(string mode)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = mode == "legacy" ? await server.ConnectAsync(client) : await Connect(server, client);
        var ui = Channel.CreateUnbounded<object>();
        client.Received += ev => ui.Writer.TryWrite(ev);
        var opening = client.ResumeRecentAsync("prior-segment", 3, Token, snapshot => ui.Writer.TryWrite(snapshot));
        if (mode == "legacy")
        {
            var call = await peer.RequestAsync("session.resume");
            Assert.False(call.Params.TryGetProperty("omit_messages", out _));
            await peer.EventAsync(Delta(1, "early"));
            await peer.ReplySnapshotAsync(call, messages: [Row(42)]);
        }
        else
        {
            string? anchor = mode == "reset" ? "anchor" : null;
            await Resume(peer, anchor, requested: "prior-segment");
            var initial = await Latest(peer, anchor);
            await peer.EventAsync(Delta(1, "early"));
            if (mode == "unsupported")
            {
                await peer.SendAsync(new { jsonrpc = "2.0", id = initial.Id, error = new { code = -32601, message = "unknown_method" } });
                await peer.ReplySnapshotAsync(await peer.RequestAsync("session.resume"), messages: [Row(42)]);
            }
            else
            {
                if (mode == "reset")
                {
                    await Reply(peer, initial, [Row(8)], reset: true);
                    await Resume(peer, "current");
                    initial = await Latest(peer, "current");
                }
                await Reply(peer, initial, [Row(42)], reset: mode == "paged");
            }
        }
        var installed = await opening;
        Assert.Same(installed, await ui.Reader.ReadAsync(Token));
        Assert.Equal("chat", installed.Id);
        Assert.Equal(42, Assert.Single(installed.Messages).Sequence);
        var delta = Assert.IsType<GatewayEvent>(await ui.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal("early", delta.Text);
        Assert.False(ui.Reader.TryRead(out _));
    }

    [Fact]
    public async Task SubmissionReconciliationUsesDisplayOrderEvenWhenRowIdsAreOutOfOrder()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var read = client.ResumeRecentAsync("chat", cancellationToken: Token);
        await Resume(peer);
        var rows = Enumerable.Range(1, 100).Select(index => new
        {
            row_kind = "message", role = "user", text = "same", row_id = 1 + index * 73 % 101,
            display_metadata = new { submission_id = $"turn-{index}" }
        }).ToArray();
        await Reply(peer, await Latest(peer, limit: 100), rows, reset: true);
        var chat = await read;
        Assert.Equal(rows.TakeLast(64).Select(row => row.display_metadata.submission_id), chat.SubmissionIds.Values.TakeLast(64));
    }

    [Fact]
    public async Task LegacyOmittedHistoryKeepsPreviewAndPartialFlagsWhenItFallsBackToForwardReading()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var open = client.ResumeRecentAsync("chat", cancellationToken: Token);
        var resume = await peer.RequestAsync("session.resume");
        Assert.False(resume.Params.TryGetProperty("omit_messages", out _));
        await peer.ResultAsync(resume, new
        {
            session_id = "chat", subscription_id = "sub", replay_epoch = "epoch", last_sequence = 1,
            execution_generation = 2, revision = 6, running = true, messages_omitted = true, message_count = 1,
            partial_assistant = "Waiting for more", info = new { profile_id = "default" }
        });
        var page = await peer.RequestAsync("session.transcript");
        Assert.Equal("oldest", page.Params.GetProperty("order").GetString());
        await Reply(peer, page, [new { role = "user", text = "preview", truncated = true, row_id = 3 }], "poll", true);
        var chat = await open;
        Assert.Equal("preview", Assert.Single(chat.Messages).Content);
        Assert.Equal(3, Assert.Single(chat.PreviewSequences));
        Assert.Equal("Waiting for more", chat.PartialAssistant);
        Assert.Null(chat.OlderCursor);
        await Ping(peer, client);
    }

    [Fact]
    public async Task LegacyAndOverstatedCapabilitiesFallBackToExistingFullResumes()
    {
        await using var server = await TestGateway.StartAsync();
        await using var legacy = new GatewayClient();
        var old = await server.ConnectAsync(legacy);
        async Task Full(Peer peer, Task<GatewaySnapshot> resume)
        {
            var call = await peer.RequestAsync("session.resume");
            Assert.False(call.Params.TryGetProperty("omit_messages", out _));
            await peer.ReplySnapshotAsync(call, messages: [Row(1), Row(2)]);
            var snapshot = await resume;
            Assert.Equal(2, snapshot.Messages.Count);
            Assert.Null(snapshot.OlderCursor);
        }
        await Full(old, legacy.ResumeRecentAsync("chat", 1, Token));
        await using var newer = new GatewayClient();
        var current = await Connect(server, newer);
        await Full(current, newer.ResumeAsync("chat", Token));
        var recent = newer.ResumeRecentAsync("chat", 2, Token);
        await Resume(current);
        var page = await Latest(current, limit: 2);
        await current.SendAsync(new { jsonrpc = "2.0", id = page.Id, error = new { code = -32601, message = "unknown_method" } });
        await Full(current, recent);
        await Full(current, newer.ResumeRecentAsync("chat", 2, Token));
    }

    [Fact]
    public async Task OnlyTheCurrentMountCanUseItsOwnCursorAndADelayedReplyCannotCrossAMount()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var first = await Mount(peer, client);
        await using var other = new GatewayClient();
        var second = await Connect(server, other);
        var foreign = await Mount(second, other);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadOlderAsync(foreign.OlderCursor!, Token));
        var delayed = client.ReadOlderAsync(first.OlderCursor!, Token);
        var call = await Latest(peer, "older");
        var replacement = await Mount(peer, client);
        await Reply(peer, call, [Row(20)], "newer");
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadOlderAsync(first.OlderCursor!, Token));
        var current = client.ReadOlderAsync(replacement.OlderCursor!, Token);
        await Reply(peer, await Latest(peer, "older"), [Row(47)]);
        Assert.Equal(47, Assert.Single((await current).Messages).Sequence);
    }

    [Fact]
    public async Task ReconnectCarriesActiveDeltasForTheSameGenerationOnlyAndInvalidatesEarlierCursors()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var original = await Mount(peer, client, running: true);
        await peer.EventAsync(Delta(1, "prefix"));
        Assert.Equal("prefix", (await Next(events)).Text);
        var delayed = client.ReadOlderAsync(original.OlderCursor!, Token);
        await Latest(peer, "older");
        peer.Abort();
        await Assert.ThrowsAsync<IOException>(() => delayed);
        var restore = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh", transcriptPaging: true);
        var replay = await next.RequestAsync("session.events.since");
        Assert.Equal(1, replay.Params.GetProperty("last_sequence").GetInt64());
        await next.ResultAsync(replay, new { replay_epoch = "epoch", latest_seq = 2, events = new[] { Delta(2, " plus replay") } });
        await Resume(next, sequence: 2, running: true);
        await Reply(next, await Latest(next), [Row(4)], "fresh-cursor", reset: true);
        await restore;
        Assert.True((await Next(events)).Replayed);
        var recovered = (await Next(events)).Snapshot!;
        Assert.Equal("prefix plus replay", recovered.PartialAssistant);
        Assert.NotNull(recovered.OlderCursor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadOlderAsync(original.OlderCursor!, Token));
        await next.EventAsync(new { type = "session.replay_gap", session_id = "chat", replay_epoch = "epoch" });
        await Resume(next, sequence: 5, running: true, generation: 2);
        await Reply(next, await Latest(next), [Row(7)], "different", reset: true);
        var changed = (await Next(events)).Snapshot!;
        Assert.Null(changed.PartialAssistant);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadOlderAsync(recovered.OlderCursor!, Token));
        await Ping(next, client);
    }

    [Fact]
    public async Task AResetNeverPrependsASecondLatestPageAndANativeAnchorIsRetriedOnce()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var open = client.ResumeRecentAsync("chat", 3, Token);
        await Resume(peer, "stale-anchor", running: true, partial: "reply");
        await Reply(peer, await Latest(peer, "stale-anchor"), [Row(1)], "new", reset: true);
        await Resume(peer, "new-anchor");
        await Reply(peer, await Latest(peer, "new-anchor"), [Row(2)], "earlier");
        var snapshot = await open;
        Assert.Null(snapshot.PartialAssistant);
        Assert.Equal(2, Assert.Single(snapshot.Messages).Sequence);
        var read = client.ReadOlderAsync(snapshot.OlderCursor!, Token);
        await Reply(peer, await Latest(peer, "earlier"), [Row(99)], "first", reset: true);
        var reset = await read;
        Assert.True(reset.Reset);
        Assert.Empty(reset.Messages);
        Assert.Null(reset.OlderCursor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadOlderAsync(snapshot.OlderCursor!, Token));
        var churn = client.ResumeRecentAsync("chat", 3, Token);
        for (int i = 0; i < 2; i++)
        {
            await Resume(peer, "stale");
            await Reply(peer, await Latest(peer, "stale"), [Row(1)], reset: true);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => churn);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("foreign-session")]
    [InlineData("foreign-profile")]
    [InlineData("subagent")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("empty-nonterminal")]
    [InlineData("invalid-kind")]
    [InlineData("invalid-id")]
    [InlineData("invalid-limit")]
    [InlineData("overlap")]
    [InlineData("cycle")]
    public async Task RejectsUnsafePagesAndUnboundedOrNonprogressingCursors(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var chat = await Mount(peer, client);
        var original = client.ReadOlderAsync(chat.OlderCursor!, Token);
        await Reply(peer, await Latest(peer, "older"), [Row(20)], "edge");
        var cursor = (await original).OlderCursor!;
        var read = client.ReadOlderAsync(cursor, Token);
        var call = await Latest(peer, "edge");
        var result = JsonSerializer.SerializeToNode(new { session_id = "chat", rows = new[] { Row(10, "private") },
            next_cursor = "oldest", reset = false })!;
        switch (fault)
        {
            case "foreign-session": result["session_id"] = "elsewhere"; break;
            case "foreign-profile": result["profile_id"] = "elsewhere"; break;
            case "subagent": result["subagent_id"] = "other"; break;
            case "duplicate": result["next_cursor"] = "edge"; break;
            case "oversized": result["next_cursor"] = new string('x', 1025); break;
            case "empty-nonterminal": result["rows"] = new JsonArray(); break;
            case "invalid-kind": result["rows"]![0]!["row_kind"] = "hidden-raw"; break;
            case "invalid-id": result["rows"]![0]!["row_id"] = -1; break;
            case "invalid-limit": result["rows"] = JsonSerializer.SerializeToNode(Enumerable.Range(1, 68).Select(i => Row(i))); break;
            case "overlap": result["rows"]![0]!["row_id"] = 54; break;
            case "cycle": result["next_cursor"] = "older"; break;
        }
        await peer.ResultAsync(call, result);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => read);
        Assert.DoesNotContain("private", error.ToString());
        await Ping(peer, client);
    }

    [Fact]
    public async Task AStartAlreadyPresentInTheDisplayPageStillDeliversItsAcknowledgementOnce()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var mount = client.ResumeRecentAsync("chat", 1, Token);
        await Resume(peer);
        var first = await Latest(peer, limit: 1);
        await peer.EventAsync(new { type = "message.start", session_id = "chat", seq = 1, replay_epoch = "epoch",
            payload = new { user_text = "my text", user_submission_id = "already-in-page" } });
        await Reply(peer, first,
            [new { row_kind = "message", role = "user", row_id = 1, text = "my text", display_metadata = new { submission_id = "already-in-page" } }],
            reset: true);
        Assert.Equal("my text", Assert.Single((await mount).Messages).Content);
        var started = await Next(events);
        Assert.Empty(started.Text);
        Assert.Equal("already-in-page", started.Payload.GetProperty("user_submission_id").GetString());
        await peer.EventAsync(new { type = "message.start", session_id = "chat", seq = 2, replay_epoch = "epoch",
            payload = new { user_text = "my text", user_submission_id = "another-turn" } });
        Assert.Equal("my text", (await Next(events)).Text);
    }
}
