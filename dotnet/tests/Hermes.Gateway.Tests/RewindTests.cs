using System.Text.Json;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class RewindTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static object[] Rows =>
    [
        new { role = "user", row_id = 1, content = "first" },
        new { role = "assistant", row_id = 2, content = "first answer" },
        new { role = "user", row_id = 3, content = "second" },
        new { role = "assistant", row_id = 4, content = "second answer" }
    ];

    static object Snapshot(object[]? messages = null, int revision = 5, int generation = 1, string id = "chat",
        string profile = "work", string owner = "default", int authority = 1, int sequence = 0, bool running = false,
        string epoch = "epoch", object[]? pending = null, string? storedId = null, bool omitted = false) => new
    {
        session_id = id, stored_session_id = storedId ?? id, subscription_id = "sub", replay_epoch = epoch,
        authority_epoch = authority, last_sequence = sequence, execution_generation = generation, revision, running,
        prompts = Array.Empty<object>(), pending = pending ?? [], messages = messages ?? Rows, messages_omitted = omitted,
        info = new { title = "A conversation", profile_id = owner, profile_name = profile }
    };

    static object Receipt(int revision = 6, int generation = 2, string id = "chat", string operation = "rewind",
        int count = 2, object? target = null) => new
    {
        session_id = id, operation, revision, execution_generation = generation, rewound_count = count,
        target_message = target ?? new { role = "user", id = 3, session_id = "chat", content = "second" },
        new_head_id = 2, replacement_message_id = (object?)null
    };

    static object Updated(string epoch = "epoch", string session = "chat") => new
    {
        type = "session.updated", session_id = "chat", seq = 1, replay_epoch = epoch,
        payload = new
        {
            session_id = session, operation = "rewind", revision = 6, execution_generation = 2,
            target_message = new { role = "user", id = 3, content = "Do not forward" }
        }
    };

    static Task ReplyAsync(Peer peer, object snapshot) => ReplyAsync(peer, "session.resume", snapshot);

    static async Task ReplyAsync(Peer peer, string method, object result) =>
        await peer.ResultAsync(await peer.RequestAsync(method), result);

    static async Task<Peer> MountAsync(TestGateway server, GatewayClient client)
    {
        var peer = await server.ConnectAsync(client);
        var mount = client.ResumeAsync("chat", Token);
        await ReplyAsync(peer, Snapshot());
        await mount;
        return peer;
    }

    static async Task<GatewayRewind> SelectAsync(Peer peer, GatewayClient client)
    {
        var read = client.PrepareRewindAsync("chat", cancellationToken: Token);
        var request = await peer.RequestAsync("session.resume");
        Assert.Equal("work", request.Params.GetProperty("profile").GetString());
        Assert.False(request.Params.TryGetProperty("omit_messages", out _));
        await peer.ResultAsync(request, Snapshot());
        var selection = await read;
        Assert.NotNull(selection);
        return selection;
    }

    static async Task<Peer> RestoreAsync(TestGateway server, GatewayClient client, object? snapshot = null,
        string instance = "instance")
    {
        var connected = client.ReconnectAsync("fresh", Token);
        var peer = await server.HandshakeAsync("fresh", instance: instance);
        await ReplyAsync(peer, "session.events.since", new { replay_epoch = "epoch", latest_seq = 0, events = Array.Empty<object>() });
        await ReplyAsync(peer, snapshot ?? Snapshot(Rows[..2], revision: 6, generation: 2));
        await connected;
        return peer;
    }

    static async Task RefuseAsync(Peer peer, Request request, string reason) =>
        await peer.SendAsync(new
        {
            jsonrpc = "2.0", id = request.Id,
            error = new { code = 4001, message = "request_failed", data = new { reason } }
        });

    [Fact]
    public async Task SelectionUsesCompleteUserRowsAndKeepsOriginalOrdinalsAcrossUnsupportedPrompts()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var snapshot = Snapshot(
        [
            new { role = "user", row_id = 10, content = "old", archived = true },
            new { role = "user", row_id = 11, content = "background", display_kind = "hidden" },
            new { role = "user", row_id = 14, content = "automatic", display_metadata = new { model_only = true } },
            new { role = "user", row_id = 16, content = "[CONTEXT COMPACTION — REFERENCE ONLY] handoff" },
            new { role = "user", row_id = 17, content = "first" },
            new { role = "user", row_id = 22, content = "photo", attachment_count = 1 },
            new { role = "assistant", row_id = 23, content = "reply" },
            new { role = "user", row_id = 20, display_kind = "steer", content = new object[]
                { " 💡", new { type = "input_text", text = " once\n" }, new { type = "text", text = "twice " } } }
        ]);
        GatewaySnapshot? published = null;
        var options = client.PrepareRewindsAsync("chat", Token, value => published = value);
        await ReplyAsync(peer, snapshot);
        var list = await options;
        Assert.NotNull(published);
        Assert.Equal([20L, 17L], list.Select(x => x.TargetMessageId));
        Assert.Equal([3, 1], list.Select(x => x.Number));
        Assert.Equal([1, 3], list.Select(x => x.TurnsBack));
        Assert.All(list, item => Assert.Equal(3, item.Total));
        Assert.Equal(" 💡 once\ntwice ", list[0].Text);
        var oldest = client.PrepareRewindAsync("chat", -1, cancellationToken: Token);
        await ReplyAsync(peer, snapshot);
        Assert.Equal(17, (await oldest)!.TargetMessageId);
        var explicitRow = client.PrepareRewindAsync("chat", targetMessageId: 20, cancellationToken: Token);
        await ReplyAsync(peer, snapshot);
        Assert.Equal(" 💡 once\ntwice ", (await explicitRow)!.Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(list[0], Token));
        Assert.Null(await client.PrepareRewindAsync("chat", 0, cancellationToken: Token));
        foreach (var unavailable in new[] { -4, 4, int.MinValue })
        {
            var selection = client.PrepareRewindAsync("chat", unavailable, cancellationToken: Token);
            await ReplyAsync(peer, snapshot);
            Assert.Null(await selection);
        }
        var assistant = client.PrepareRewindAsync("chat", targetMessageId: 23, cancellationToken: Token);
        await ReplyAsync(peer, snapshot);
        Assert.Null(await assistant);
    }

    [Fact]
    public async Task LargePickerCapsEligibleRowsButExplicitOlderTargetsRemainAvailable()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var rows = Enumerable.Range(1, 235).Select(i => (object)new { role = "user", row_id = i, text = "turn " + i }).ToArray();
        var options = client.PrepareRewindsAsync("chat", Token);
        await ReplyAsync(peer, Snapshot(rows));
        var page = await options;
        Assert.Equal(200, page.Count);
        Assert.Equal(235, page[0].Number);
        Assert.Equal(36, page[^1].Number);
        var first = client.PrepareRewindAsync("chat", targetMessageId: 1, cancellationToken: Token);
        await ReplyAsync(peer, Snapshot(rows));
        Assert.Equal(235, (await first)!.TurnsBack);
    }

    [Fact]
    public async Task UnsupportedLatestPromptNeverFallsBackToAnEarlierTextPrompt()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        object[] unsafeTurns =
        [
            new { role = "user", row_id = 3, content = new object[] { new { type = "text", text = "caption" }, new { type = "image_url" } } },
            new { role = "user", row_id = 3, content = "picture", display_metadata = new { attachment_refs = new[] { "@image:owner" } } },
            new { role = "user", row_id = 3, text = "image", attachment_count = 1 },
            new { role = "user", row_id = 3, content = "caption", attachments = new[] { new { path = "private" } } },
            new { role = "user", row_id = 3, content = "please check @file:project.pdf" },
            new { role = "user", row_id = 3, content = "bogus", display_content = "display only" },
            new { role = "user", row_id = 3, content = new[] { new { type = "text", text = "hello", citations = true } } },
            new { role = "user", row_id = 3, content = "preview", truncated = true },
            new { role = "user", row_id = 3, content = "   " },
            new { role = "user", content = "no durable ID" }
        ];
        foreach (var turn in unsafeTurns)
        {
            var read = client.PrepareRewindAsync("chat", cancellationToken: Token);
            await ReplyAsync(peer, Snapshot([Rows[0], turn]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => read);
            Assert.Null(client.PendingRewind("chat"));
        }
        var busy = client.PrepareRewindAsync("chat", cancellationToken: Token);
        await ReplyAsync(peer, Snapshot(running: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => busy);
        var duplicate = client.PrepareRewindAsync("chat", cancellationToken: Token);
        await ReplyAsync(peer, Snapshot([Rows[0], Rows[0]]));
        await Assert.ThrowsAsync<InvalidDataException>(() => duplicate);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.MutateAsync("chat", "rewind", new { target_message_id = 3 }, cancellationToken: Token));
    }

    [Fact]
    public async Task DroppedReceiptRequiresExplicitReplayOfTheExactNamedProfileRequestAndNeverReDerives()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        var first = client.RewindAsync(cut, Token);
        var sent = await peer.RequestAsync("session.mutate");
        Assert.Equal(7, sent.Params.EnumerateObject().Count());
        Assert.Equal("work", sent.Params.GetProperty("profile").GetString());
        Assert.Equal("chat", sent.Params.GetProperty("session_id").GetString());
        Assert.Equal("rewind", sent.Params.GetProperty("operation").GetString());
        Assert.Equal(cut.RequestId, sent.Params.GetProperty("request_id").GetString());
        Assert.Equal(5, sent.Params.GetProperty("expected_revision").GetInt64());
        Assert.Equal(1, sent.Params.GetProperty("expected_generation").GetInt64());
        Assert.Equal("{\"target_message_id\":3}", sent.Params.GetProperty("payload").GetRawText());
        Assert.True(cut.Pending);
        Assert.False(cut.Committed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(cut, Token));
        peer.Abort();
        await Assert.ThrowsAnyAsync<IOException>(() => first);
        var next = await RestoreAsync(server, client);
        Assert.Same(cut, client.PendingRewind("chat"));
        Assert.Same(cut, await client.PrepareRewindAsync("chat", cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PrepareRewindAsync("chat", 2, cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PrepareRewindsAsync("chat", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenameAsync("chat", "new", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitAsync("chat", "try again", cancellationToken: Token));
        var retry = client.RewindAsync(cut, Token);
        var repeated = await next.RequestAsync("session.mutate");
        Assert.Equal(sent.Params.GetRawText(), repeated.Params.GetRawText());
        await next.ResultAsync(repeated, Receipt());
        await ReplyAsync(next, Snapshot(Rows[..2], revision: 6, generation: 2));
        var result = await retry;
        Assert.Equal(2, result.RewoundCount);
        Assert.Equal(3, result.TargetMessageId);
        Assert.Equal("second", result.Text);
        Assert.Equal(["first", "first answer"], result.Snapshot.Messages.Select(x => x.Content));
        Assert.True(cut.Committed);
        Assert.False(cut.Pending);
        Assert.Null(client.PendingRewind("chat"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(cut, Token));
    }

    [Fact]
    public async Task LostRefreshReadsOnlyAValidatedCanonicalSnapshotAndOrdersItBeforeNewEvents()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        var first = client.RewindAsync(cut, Token);
        await ReplyAsync(peer, "session.mutate", Receipt());
        await peer.RequestAsync("session.resume");
        Assert.True(cut.Pending && cut.Committed);
        peer.Abort();
        await Assert.ThrowsAnyAsync<IOException>(() => first);
        var next = await RestoreAsync(server, client);
        Assert.Same(cut, client.PendingRewind("chat"));
        var stale = client.RewindAsync(cut, Token);
        await ReplyAsync(next, Snapshot(revision: 6, generation: 2));
        await Assert.ThrowsAsync<InvalidDataException>(() => stale);
        Assert.True(cut.Pending && cut.Committed);
        var queue = Channel.CreateUnbounded<string>();
        client.Received += e => queue.Writer.TryWrite(e.Type);
        var retry = client.RewindAsync(cut, Token, snap => queue.Writer.TryWrite(snap.Rewound ? "rewound" : "ordinary"));
        var refresh = await next.RequestAsync("session.resume");
        await next.EventAsync(Updated());
        await next.EventAsync(new { type = "message.delta", session_id = "chat", seq = 2, replay_epoch = "epoch",
            execution_generation = 3, payload = new { text = "next turn" } });
        await next.ResultAsync(refresh, Snapshot(Rows[..2], revision: 6, generation: 2, sequence: 1));
        var refreshed = await retry;
        Assert.True(refreshed.Snapshot.Rewound);
        Assert.Equal("rewound", await queue.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal("message.delta", await queue.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Null(client.PendingRewind("chat"));
    }

    [Theory]
    [InlineData("revision_conflict")]
    [InlineData("stale_generation")]
    [InlineData("session_busy")]
    [InlineData("invalid_params")]
    [InlineData("session_archived")]
    public async Task DefinitiveRefusalsRetireTheOriginalRequestAndRequireFreshConfirmation(string reason)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        var call = client.RewindAsync(cut, Token);
        await RefuseAsync(peer, await peer.RequestAsync("session.mutate"), reason);
        await Assert.ThrowsAsync<GatewayRpcException>(() => call);
        Assert.False(cut.Pending || cut.Committed);
        Assert.Null(client.PendingRewind("chat"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(cut, Token));
        var next = await SelectAsync(peer, client);
        Assert.NotEqual(cut.RequestId, next.RequestId);
    }

    [Fact]
    public async Task OutcomeUnknownRefusesSubstitutionAndCanBeReconciledByTheExactExplicitTarget()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var prep = client.PrepareRewindAsync("chat", targetMessageId: 3, cancellationToken: Token);
        await ReplyAsync(peer, Snapshot());
        var cut = await prep;
        Assert.NotNull(cut);
        var call = client.RewindAsync(cut, Token);
        var attempt = await peer.RequestAsync("session.mutate");
        await RefuseAsync(peer, attempt, "outcome_unknown");
        await Assert.ThrowsAsync<GatewayRpcException>(() => call);
        Assert.Same(cut, await client.PrepareRewindAsync("chat", targetMessageId: 3, cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PrepareRewindAsync("chat", targetMessageId: 1, cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PrepareRewindAsync("chat", cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BranchAsync("chat", cancellationToken: Token));
        Assert.Same(cut, client.PendingRewind("chat"));
        var committed = client.RewindAsync(cut, Token);
        var retried = await peer.RequestAsync("session.mutate");
        Assert.Equal(attempt.Params.GetRawText(), retried.Params.GetRawText());
        await peer.ResultAsync(retried, Receipt());
        await ReplyAsync(peer, Snapshot(Rows[..2], revision: 6, generation: 2));
        Assert.Equal("second", (await committed).Text);
        Assert.Null(client.PendingRewind("chat"));
    }

    [Fact]
    public async Task GenericOutcomeUnknownAlsoSurvivesAConflictingOperationAndBlocksRewind()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var first = client.BranchAsync("chat", "original", 3, Token);
        var lost = await peer.RequestAsync("session.mutate");
        await RefuseAsync(peer, lost, "outcome_unknown");
        await Assert.ThrowsAsync<GatewayRpcException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BranchAsync("chat", "different", 1, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ArchiveAsync("chat", true, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PrepareRewindAsync("chat", cancellationToken: Token));
        var second = client.BranchAsync("chat", "original", 3, Token);
        var retry = await peer.RequestAsync("session.mutate");
        Assert.Equal(lost.Params.GetRawText(), retry.Params.GetRawText());
        await peer.ResultAsync(retry, new { session_id = "chat", operation = "branch", branched_session_id = "child", revision = 6 });
        Assert.Equal("child", await second);
    }

    [Fact]
    public async Task CancellationBeforeTheWriteIsCleanAndCancellationAfterTheWriteKeepsTheOriginalRequest()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RewindAsync(cut, new CancellationToken(true)));
        Assert.Null(client.PendingRewind("chat"));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var call = client.RewindAsync(cut, cancel.Token);
        var request = await peer.RequestAsync("session.mutate");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(cut.Pending);
        await peer.ResultAsync(request, Receipt());
        var retry = client.RewindAsync(cut, Token);
        var replay = await peer.RequestAsync("session.mutate");
        Assert.Equal(request.Params.GetRawText(), replay.Params.GetRawText());
        await peer.ResultAsync(replay, Receipt());
        await ReplyAsync(peer, Snapshot(Rows[..2], revision: 6, generation: 2));
        await retry;
        Assert.False(cut.Pending);
    }

    [Fact]
    public async Task ForgedOrInconsistentReceiptsNeverProduceTextOrRefreshBeforeAValidReceipt()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        object[] invalid =
        [
            Receipt(revision: 5), Receipt(revision: 7), Receipt(generation: 1), Receipt(id: "elsewhere"),
            Receipt(operation: "branch"), Receipt(count: 0),
            Receipt(target: new { role = "user", id = 1, content = "second" }),
            Receipt(target: new { role = "assistant", id = 3, content = "second" }),
            Receipt(target: new { role = "user", id = 3, content = "unreviewed secret" }),
            Receipt(target: new { role = "user", id = 3, content = "second", session_id = "another" }),
            Receipt(target: new { role = "user", id = 3, content = "second", attachment_count = 1 })
        ];
        foreach (var bad in invalid)
        {
            var call = client.RewindAsync(cut, Token);
            var attempt = await peer.RequestAsync("session.mutate");
            Assert.Equal(cut.RequestId, attempt.Params.GetProperty("request_id").GetString());
            await peer.ResultAsync(attempt, bad);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => call);
            Assert.DoesNotContain("secret", error.Message);
            Assert.True(cut.Pending);
            Assert.False(cut.Committed);
        }
        var final = client.RewindAsync(cut, Token);
        await ReplyAsync(peer, "session.mutate", Receipt());
        await ReplyAsync(peer, Snapshot(Rows[..2], revision: 6, generation: 2));
        Assert.Equal("second", (await final).Text);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("owner")]
    [InlineData("physical")]
    [InlineData("epoch")]
    [InlineData("redirect")]
    public async Task ReconnectNeverRetargetsAnAmbiguousCut(string change)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        var first = client.RewindAsync(cut, Token);
        await peer.RequestAsync("session.mutate");
        peer.Abort();
        await Assert.ThrowsAnyAsync<IOException>(() => first);
        Assert.True(cut.Pending);
        var current = Snapshot(profile: change == "profile" ? "another" : "work",
            storedId: change == "physical" ? "elsewhere" : null, authority: change == "epoch" ? 9 : 1,
            id: change == "redirect" ? "different" : "chat");
        await RestoreAsync(server, client, current, change == "owner" ? "new-process" : "instance");
        Assert.Null(client.PendingRewind("chat"));
        Assert.False(cut.Pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(cut, Token));
    }

    [Fact]
    public async Task ARefreshForAnotherOwnerNeitherPublishesNorRetainsTheOriginalPrompt()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        GatewaySnapshot? published = null;
        var call = client.RewindAsync(cut, Token, snap => published = snap);
        await ReplyAsync(peer, "session.mutate", Receipt());
        await ReplyAsync(peer, Snapshot(Rows[..2], revision: 6, generation: 2, profile: "other"));
        await Assert.ThrowsAsync<InvalidDataException>(() => call);
        Assert.True(cut.Committed);
        Assert.False(cut.Pending);
        Assert.Null(published);
        Assert.Null(client.PendingRewind("chat"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(cut, Token));
    }

    [Fact]
    public async Task FreshSelectionIsBoundToOneClientMountAndBecomesStaleAfterOtherWrites()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        await using var another = new GatewayClient();
        var peer = await MountAsync(server, client);
        await MountAsync(server, another);
        var cut = await SelectAsync(peer, client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => another.RewindAsync(cut, Token));
        var send = client.SubmitAsync("chat", "another prompt", "outgoing", Token);
        await ReplyAsync(peer, "prompt.submit", new
        {
            @ref = new { session_id = "chat", profile_id = "default" }, admission_id = "next", status = "admitted"
        });
        await send;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(cut, Token));

        var fresh = await SelectAsync(peer, client);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Received += _ => delivered.TrySetResult();
        await peer.EventAsync(new { type = "session.info", session_id = "chat", seq = 1, replay_epoch = "epoch",
            execution_generation = 2, payload = new { revision = 6 } });
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(fresh, Token));
    }

    [Theory]
    [InlineData("epoch")]
    [InlineData("rotated")]
    public async Task OtherViewersReplaceHistoryThroughVerifiedSnapshotsWithoutExposingTheCutPrompt(string epoch)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var queue = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => queue.Writer.TryWrite(item);
        await peer.EventAsync(Updated(epoch));
        var refresh = await peer.RequestAsync("session.resume");
        Assert.Equal("chat", refresh.Params.GetProperty("session_id").GetString());
        Assert.False(queue.Reader.TryRead(out _));
        await peer.ResultAsync(refresh, Snapshot(Rows[..2], revision: 6, generation: 2, epoch: epoch, sequence: 1));
        var update = await queue.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal("session.snapshot", update.Type);
        Assert.True(update.Snapshot?.Rewound);
        Assert.Equal(2, update.Snapshot!.Messages.Count);
        Assert.Equal(6, update.Snapshot.Revision);
        Assert.Equal(2, update.ExecutionGeneration);
        Assert.DoesNotContain("Do not forward", update.Payload.GetRawText());
        var ordinary = client.ResumeAsync("chat", Token);
        await ReplyAsync(peer, Snapshot(Rows[..2], revision: 6, generation: 2, epoch: epoch, sequence: 1));
        Assert.False((await ordinary).Rewound);
    }

    [Fact]
    public async Task ReplayedRewindPublishesOnlyTheCanonicalReplacement()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var queue = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => queue.Writer.TryWrite(item);
        peer.Abort();
        var connected = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh");
        await ReplyAsync(next, "session.events.since", new { replay_epoch = "epoch", latest_seq = 1, events = new[] { Updated() } });
        await ReplyAsync(next, Snapshot(Rows[..2], revision: 6, generation: 2, sequence: 1));
        await connected;
        Assert.True(queue.Reader.TryRead(out var result));
        Assert.Equal("session.snapshot", result.Type);
        Assert.True(result.Snapshot?.Rewound);
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData("session")]
    [InlineData("revision")]
    [InlineData("generation")]
    [InlineData("profile")]
    public async Task AnInvalidRewindNotificationRefreshDoesNotReplaceTheView(string mismatch)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var ended = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => queue.Writer.TryWrite(item);
        client.Disconnected += error => ended.TrySetResult(error);
        await peer.EventAsync(Updated());
        await ReplyAsync(peer, Snapshot(Rows[..2], revision: mismatch == "revision" ? 5 : 6,
            generation: mismatch == "generation" ? 1 : 2, id: mismatch == "session" ? "other" : "chat",
            owner: mismatch == "profile" ? "other" : "default", sequence: 1));
        Assert.IsType<InvalidDataException>(await ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task OmittedSnapshotsAndQueuedInputCannotAuthoriseTheLossyDisplayProjection()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var old = await SelectAsync(peer, client);
        var omitted = client.PrepareRewindsAsync("chat", Token);
        await ReplyAsync(peer, Snapshot([], omitted: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => omitted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(old, Token));
        var waiting = client.PrepareRewindAsync("chat", cancellationToken: Token);
        await ReplyAsync(peer, Snapshot(pending:
            [new { input_id = "next", admission_id = "owner-next", text = "next", status = "queued" }]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        Assert.Null(client.PendingRewind("chat"));
    }

    [Fact]
    public async Task ACanonicalRedirectOnExplicitOpenRetiresEveryHandleForThePreviousOwner()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        var call = client.RewindAsync(cut, Token);
        await RefuseAsync(peer, await peer.RequestAsync("session.mutate"), "outcome_unknown");
        await Assert.ThrowsAsync<GatewayRpcException>(() => call);
        var remount = client.ResumeRecentAsync("chat", cancellationToken: Token);
        await ReplyAsync(peer, Snapshot(id: "other"));
        Assert.Equal("other", (await remount).Id);
        Assert.False(cut.Pending);
        Assert.Null(client.PendingRewind("chat"));
        Assert.Null(client.PendingRewind("other"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindAsync(cut, Token));
    }

    [Fact]
    public async Task AnArrivingOwnerUpdateInvalidatesASelectionEvenIfEventDeliveryIsDelayed()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await MountAsync(server, client);
        var cut = await SelectAsync(peer, client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        client.Received += e =>
        {
            if (e.Type == "test.delay")
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(5), Token);
            }
        };
        await peer.EventAsync(new { type = "test.delay", session_id = "chat", seq = 1, replay_epoch = "epoch", payload = new { } });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var confirm = client.RewindAsync(cut, Token);
        try
        {
            await peer.EventAsync(new { type = "session.info", session_id = "chat", seq = 2, replay_epoch = "epoch",
                execution_generation = 1, payload = new { queue_held = true } });
            var barrier = client.RequestAsync("test.barrier", cancellationToken: Token);
            await ReplyAsync(peer, "test.barrier", new { });
            await barrier;
        }
        finally { release.Set(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => confirm);
        Assert.Null(client.PendingRewind("chat"));
    }
}
