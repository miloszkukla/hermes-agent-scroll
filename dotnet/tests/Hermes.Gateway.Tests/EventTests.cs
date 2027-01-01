using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class EventTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static object Delta(int sequence, string text, string epoch = "epoch", int generation = 1) => new
    {
        type = "message.delta", session_id = "chat", seq = sequence, replay_epoch = epoch,
        execution_generation = generation, payload = new { text }
    };

    static object Replay(int latest, object[] events, bool more = false) => new
    {
        replay_epoch = "epoch", latest_seq = latest, events, more, truncated = false, snapshot_required = false
    };

    static ChannelReader<GatewayEvent> Listen(GatewayClient client)
    {
        var queue = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += item => queue.Writer.TryWrite(item);
        client.Disconnected += error => queue.Writer.TryComplete(error);
        return queue.Reader;
    }

    static async Task<GatewayEvent> NextAsync(ChannelReader<GatewayEvent> queue) =>
        await queue.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);

    [Fact]
    public async Task ReplayedEventsFillAnActiveGapBeforeHeldLiveFrames()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var queue = Listen(client);
        await peer.MountAsync(client, 1);
        await peer.EventAsync(Delta(4, "four"));
        var firstPage = await peer.RequestAsync("session.events.since");
        Assert.Equal(1, firstPage.Params.GetProperty("last_sequence").GetInt64());
        Assert.Equal("epoch", firstPage.Params.GetProperty("replay_epoch").GetString());
        Assert.True(firstPage.Params.GetProperty("max_bytes").GetInt64() > 0);
        await peer.EventAsync(Delta(5, "five"));
        await peer.ResultAsync(firstPage, Replay(4, [Delta(2, "two")], true));
        var secondPage = await peer.RequestAsync("session.events.since");
        Assert.Equal(2, secondPage.Params.GetProperty("last_sequence").GetInt64());
        await peer.ResultAsync(secondPage, Replay(4, [Delta(3, "three"), Delta(4, "four")]));
        await peer.EventAsync(Delta(5, "duplicate"));
        await peer.EventAsync(Delta(6, "six"));
        var events = new List<GatewayEvent>();
        for (var i = 0; i < 5; i++)
            events.Add(await NextAsync(queue));
        Assert.Equal(["two", "three", "four", "five", "six"], events.Select(e => e.Text));
        Assert.Equal([true, true, true, false, false], events.Select(e => e.Replayed));
    }

    [Fact]
    public async Task TruncatedGapReloadsSnapshotAndRejectsLateExecutionFrames()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var queue = Listen(client);
        await peer.MountAsync(client);
        await peer.EventAsync(Delta(8, "tail alone"));
        var replay = await peer.RequestAsync("session.events.since");
        await peer.ResultAsync(replay, new
        {
            replay_epoch = "epoch", snapshot_required = true, truncated = true, latest_seq = 8,
            events = new[] { Delta(8, "must not dispatch") }
        });
        var resume = await peer.RequestAsync("session.resume");
        await peer.ReplySnapshotAsync(resume, 8, generation: 3, messages:
            [new { role = "assistant", content = "full answer", row_id = 71 }]);
        var snapshot = await NextAsync(queue);
        Assert.Equal("session.snapshot", snapshot.Type);
        Assert.Equal("full answer", Assert.Single(snapshot.Snapshot!.Messages).Content);
        await peer.EventAsync(Delta(9, "old generation", generation: 2));
        await peer.EventAsync(Delta(10, "new generation", generation: 3));
        Assert.Equal("new generation", (await NextAsync(queue)).Text);
    }

    [Fact]
    public async Task NewEpochStartsFromAuthoritativeWatermarkRatherThanOldCounter()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var queue = Listen(client);
        await peer.MountAsync(client, 100);
        await peer.EventAsync(Delta(1, "new epoch", "replacement"));
        var resume = await peer.RequestAsync("session.resume");
        await peer.ReplySnapshotAsync(resume, 1, epoch: "replacement");
        var restored = await NextAsync(queue);
        Assert.Equal("replacement", restored.ReplayEpoch);
        Assert.Equal(1, restored.Sequence);
        await peer.EventAsync(Delta(2, "fresh", "replacement"));
        Assert.Equal("fresh", (await NextAsync(queue)).Text);
    }

    [Fact]
    public async Task LostSubmissionAckDoesNotResendInputOnReconnect()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var restored = new TaskCompletionSource<GatewaySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Received += item =>
        {
            if (item.Snapshot != null)
                restored.TrySetResult(item.Snapshot);
        };
        await peer.MountAsync(client, 9);
        var submit = client.SubmitAsync("chat", "one send only", "stable-input", Token);
        var input = await peer.RequestAsync("prompt.submit");
        Assert.Equal("stable-input", input.Params.GetProperty("submission_id").GetString());
        peer.Abort();
        var missing = await Assert.ThrowsAsync<GatewaySubmissionException>(() => submit);
        Assert.Equal("stable-input", missing.SubmissionId);
        Assert.Equal("chat", missing.SessionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReconnectAsync(Token));
        var reconnect = client.ReconnectAsync("fresh-grant", Token);
        var second = await server.HandshakeAsync("fresh-grant");
        var replay = await second.RequestAsync("session.events.since");
        Assert.Equal(9, replay.Params.GetProperty("last_sequence").GetInt64());
        await second.ResultAsync(replay, Replay(10, [Delta(10, "done")]));
        var attach = await second.RequestAsync("session.resume");
        await second.ReplySnapshotAsync(attach, 10, messages:
            [new { role = "user", content = "one send only" }, new { role = "assistant", content = "done" }]);
        await reconnect;
        Assert.Equal(["one send only", "done"], (await restored.Task.WaitAsync(Token)).Messages.Select(x => x.Content));
        var check = client.RequestAsync("ping", cancellationToken: Token);
        var ping = await second.RequestAsync("ping");
        await second.ResultAsync(ping, new { pong = true });
        await check;
    }

    [Fact]
    public async Task ReconnectWillNotSendSessionInformationToADifferentProfile()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var reconnect = client.ReconnectAsync("wrong-profile", Token);
        var second = await server.HandshakeAsync("wrong-profile", "other", accept: false);
        await Assert.ThrowsAsync<InvalidDataException>(() => reconnect);
        await Assert.ThrowsAsync<ChannelClosedException>(() => second.ReadFrameAsync());
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task LostMutationReceiptRetainsTheOriginalRevisionAndGenerationOnExplicitRetry()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var first = client.BranchAsync("chat", "copy", 4, Token);
        var edit = await peer.RequestAsync("session.mutate");
        Assert.Equal("branch", edit.Params.GetProperty("operation").GetString());
        Assert.Equal(5, edit.Params.GetProperty("expected_revision").GetInt64());
        Assert.Equal(1, edit.Params.GetProperty("expected_generation").GetInt64());
        Assert.Equal(4, edit.Params.GetProperty("payload").GetProperty("through_message_id").GetInt64());
        peer.Abort();
        await Assert.ThrowsAnyAsync<IOException>(() => first);
        var reconnect = client.ReconnectAsync("new", Token);
        var second = await server.HandshakeAsync("new");
        var replay = await second.RequestAsync("session.events.since");
        await second.ResultAsync(replay, Replay(0, []));
        var resume = await second.RequestAsync("session.resume");
        await second.ReplySnapshotAsync(resume, revision: 6, generation: 2);
        await reconnect;
        var retry = client.BranchAsync("chat", "copy", 4, Token);
        var same = await second.RequestAsync("session.mutate");
        Assert.Equal(edit.Params.GetRawText(), same.Params.GetRawText());
        await second.ResultAsync(same, new { session_id = "chat", operation = "branch", branched_session_id = "child", revision = 6 });
        Assert.Equal("child", await retry);
    }

    [Fact]
    public async Task SnapshotProjectsDurableToolRowsAndDisplayTextWithoutHiddenInput()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var snapshot = await peer.MountAsync(client, messages:
        [
            new { role = "user", display_kind = "hidden", content = "system-generated" },
            new { role = "user", content = "model-visible", display_content = "display-visible", timestamp = 42.5, row_id = 3 },
            new { role = "assistant", tool_calls = new[] { new { id = "tool1", function = new { name = "read_file", arguments = "{}" } } } },
            new { role = "tool", name = "read_file", content = "contents", tool_call_id = "tool1", row_id = 5 },
            new { role = "assistant", content = new[] { new { type = "text", text = "response" } } }
        ]);
        Assert.Equal(4, snapshot.Messages.Count);
        Assert.Equal("display-visible", snapshot.Messages[0].Content);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(42500), snapshot.Messages[0].Timestamp);
        Assert.Equal("read_file", Assert.Single(snapshot.Messages[1].ToolCalls!).Name);
        Assert.Equal("tool1", snapshot.Messages[2].ToolCallId);
        Assert.Equal(5, snapshot.Messages[2].Sequence);
        Assert.Equal("response", snapshot.Messages[3].Content);
    }

    [Fact]
    public async Task CanonicalApprovalCannotBeAnsweredByTheNextTurnOrAnotherPrompt()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var queue = Listen(client);
        var snapshot = await peer.MountAsync(client, prompts:
            [new { prompt_id = "initial", execution_generation = 1, kind = "approval", choices = new[] { "once", "deny" }, command = "old" }]);
        var old = Assert.Single(snapshot.Prompts);
        Assert.True(client.IsPromptCurrent(old));
        Assert.False(client.IsPromptCurrent(old with { }));
        await peer.EventAsync(new
        {
            type = "approval.request", session_id = "chat", execution_generation = 2, seq = 1, replay_epoch = "epoch",
            payload = new { prompt_id = "current", execution_generation = 2, kind = "approval", choices = new[] { "once", "deny" }, command = "inspect" }
        });
        var current = (await NextAsync(queue)).Prompt!;
        Assert.False(client.IsPromptCurrent(old));
        Assert.True(client.IsPromptCurrent(current));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(old, "once", Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RespondAsync(current, "always", Token));
        var accept = client.RespondAsync(current, "once", Token);
        var response = await peer.RequestAsync("approval.respond");
        Assert.Equal("current", response.Params.GetProperty("prompt_id").GetString());
        Assert.Equal(2, response.Params.GetProperty("execution_generation").GetInt64());
        Assert.Equal("once", response.Params.GetProperty("choice").GetString());
        Assert.False(response.Params.TryGetProperty("answer", out _));
        await peer.ResultAsync(response, new { status = "resolved", prompt_id = "current" });
        await accept;
        Assert.False(client.IsPromptCurrent(current));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(current, "once", Token));
    }

    [Fact]
    public async Task ANewTurnOnTheWireInvalidatesAQuestionWhileProjectionIsBlocked()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var original = Assert.Single((await peer.MountAsync(client, prompts:
            [new { prompt_id = "ask", execution_generation = 1, kind = "approval", choices = new[] { "once", "deny" }, command = "inspect" }])).Prompts);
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
            await peer.EventAsync(Delta(1, "Previous turn"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var barrier = client.RequestAsync("session.info", new { session_id = "chat" }, Token);
            var request = await peer.RequestAsync("session.info");
            await peer.EventAsync(new { type = "message.start", session_id = "chat", replay_epoch = "epoch", seq = 2,
                execution_generation = 2, payload = new { text = "New turn" } });
            await peer.ResultAsync(request, new { session_id = "chat" });
            await barrier;
            Assert.False(client.IsPromptCurrent(original));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(original, "once", Token));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task AReviewDoesNotSurviveRemountOrPermitARetryWhileWaitingForItsReply()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        object[] prompts = [new { prompt_id = "same", execution_generation = 1, kind = "approval",
            choices = new[] { "once", "deny" }, command = "inspect" }];
        var first = Assert.Single((await peer.MountAsync(client, prompts: prompts)).Prompts);
        var remount = client.ResumeAsync("chat", Token);
        var resume = await peer.RequestAsync("session.resume");
        Assert.False(client.IsPromptCurrent(first));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(first, "once", Token));
        await peer.ReplySnapshotAsync(resume, prompts: prompts);
        var second = Assert.Single((await remount).Prompts);
        Assert.True(client.IsPromptCurrent(second));
        Assert.False(client.IsPromptCurrent(first));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var response = client.RespondAsync(second, "deny", stop.Token);
        var sent = await peer.RequestAsync("approval.respond");
        Assert.Equal("deny", sent.Params.GetProperty("choice").GetString());
        Assert.False(client.IsPromptCurrent(second));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(second, "once", Token));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(second, "deny", Token));
        await peer.MountAsync(client);
    }

    [Fact]
    public async Task BatchApprovalRequiresExplicitJobSelection()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var snapshot = await peer.MountAsync(client, prompts:
            [new
            {
                prompt_id = "schedule", execution_generation = 1, kind = "approval", choices = new[] { "once", "deny" },
                jobs = new[] { new { index = 1, name = "job one" }, new { index = 2, name = "job two" } }
            }]);
        var prompt = Assert.Single(snapshot.Prompts);
        await Assert.ThrowsAsync<ArgumentException>(() => client.RespondAsync(prompt, "once", Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RespondApprovalAsync(prompt, "once", [3], Token));
        var allowOne = client.RespondApprovalAsync(prompt, "once", [2], Token);
        var response = await peer.RequestAsync("approval.respond");
        Assert.Equal("[2]", response.Params.GetProperty("include").GetRawText());
        await peer.ResultAsync(response, new { status = "resolved", prompt_id = "schedule" });
        await allowOne;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerResponseIdsMustBeUniqueAcrossLiveSessions(bool restored)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += _ => closed.TrySetResult();
        var incoming = Listen(client);
        object RequestFor(string session) => new
        {
            jsonrpc = "2.0", method = "approval", id = "shared-id",
            @params = new { session_id = session, command = "inspect", choices = new[] { "once", "deny" } }
        };
        var original = Assert.Single((await peer.MountAsync(client, requests: [RequestFor("chat")])).Prompts);
        var second = client.ResumeAsync("another", Token);
        await peer.ResultAsync(await peer.RequestAsync("session.resume"), new
        {
            session_id = "another", subscription_id = "other", replay_epoch = "epoch", execution_generation = 1,
            revision = 2, last_sequence = 0, info = new { profile_id = "default" }, messages = Array.Empty<object>(),
            open_requests = restored ? new[] { RequestFor("another") } : Array.Empty<object>()
        });
        if (restored)
        {
            var refusal = await Assert.ThrowsAsync<InvalidDataException>(() => second);
            Assert.Contains("reused across conversations", refusal.Message);
        }
        else
        {
            await second;
            await peer.SendAsync(RequestFor("another"));
        }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False(client.IsPromptCurrent(original));
        Assert.False(incoming.TryRead(out _));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ServerRequestUsesThePeerIdAndWithdrawnRequestsCannotBeAnswered()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var queue = Listen(client);
        await peer.MountAsync(client);
        await peer.SendAsync(new
        {
            jsonrpc = "2.0", method = "clarify", id = "srq-1",
            @params = new { session_id = "chat", questions = new[] { new { qid = "a", question = "Which?", choices = new[] { "A", "B" } } } }
        });
        var prompt = (await NextAsync(queue)).Prompt!;
        Assert.True(prompt.IsServerRequest);
        Assert.Equal("Which?", prompt.Text);
        await client.RespondAsync(prompt, "B", Token);
        var result = await peer.ReadFrameAsync();
        Assert.Equal("srq-1", result.GetProperty("id").GetString());
        Assert.Equal("B", result.GetProperty("result").GetProperty("answers").GetProperty("a").GetString());
        await peer.SendAsync(new
        {
            jsonrpc = "2.0", method = "approval", id = "srq-2",
            @params = new { session_id = "chat", request_id = "different", command = "inspect", choices = new[] { "once", "deny" } }
        });
        var second = (await NextAsync(queue)).Prompt!;
        await peer.EventAsync(new { type = "request.cancel", session_id = "chat", payload = new { id = "srq-2" } });
        Assert.Equal("request.cancel", (await NextAsync(queue)).Type);
        Assert.False(client.IsPromptCurrent(second));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RespondAsync(second, "once", Token));
        await peer.SendAsync(new { jsonrpc = "2.0", method = "device.exec", id = "srq-3", @params = new { session_id = "chat" } });
        var refusal = await peer.ReadFrameAsync();
        Assert.Equal("srq-3", refusal.GetProperty("id").GetString());
        Assert.Equal(-32601, refusal.GetProperty("error").GetProperty("code").GetInt32());
    }
}
