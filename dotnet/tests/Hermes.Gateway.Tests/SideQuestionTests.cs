using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class SideQuestionTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;
    const string Question = "What does this mean? 👋";
    const string TaskId = "btw_261a4e";

    static async Task<Peer> Connect(TestGateway server, GatewayClient client, bool native = false)
    {
        var connecting = client.ConnectAsync(server.Endpoint, "ticket", Token);
        var peer = await server.HandshakeAsync("ticket", sideQuestions: native);
        await connecting;
        return peer;
    }

    static async Task Mount(Peer peer, GatewayClient client, string session = "chat")
    {
        var mounting = client.ResumeSummaryAsync(session, Token);
        var call = await peer.RequestAsync("session.resume");
        Assert.Equal(session, call.Params.String("session_id"));
        Assert.True(call.Params.Flag("omit_messages"));
        await peer.ResultAsync(call, new
        {
            session_id = session, stored_session_id = session, authority_epoch = 3,
            subscription_id = "private-sub", replay_epoch = "epoch", last_sequence = 0,
            execution_generation = 1, revision = 2, running = false, messages_omitted = true,
            info = new { title = "Synthetic", profile_id = "default", profile_name = "demo" }
        });
        Assert.Empty((await mounting).Messages);
    }

    static async Task<Request> Ask(Peer peer, string session = "chat", string question = Question)
    {
        var request = await peer.RequestAsync("prompt.btw");
        Assert.Equal(session, request.Params.String("session_id"));
        Assert.Equal(question, request.Params.String("text"));
        Assert.Equal(2, request.Params.EnumerateObject().Count());
        return request;
    }

    static object Completion(int seq, string task = TaskId, string answer = "response", string question = Question,
        string session = "chat") => new
    {
        type = "btw.complete", session_id = session, seq, replay_epoch = "epoch",
        payload = new { task_id = task, question, text = answer }
    };

    static object PrivateCompletion(string task = TaskId, string answer = "private answer") => new
    {
        type = "btw.complete", session_id = "chat", authority_epoch = 3, subscription_id = "private-sub", replay_epoch = "epoch",
        payload = new { task_id = task, question = Question, text = answer }
    };

    static async Task Ping(Peer peer, GatewayClient client)
    {
        var check = client.RequestAsync("ping", cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("ping"), new { pong = true });
        Assert.True((await check).Flag("pong"));
    }

    static async Task Admitted(GatewayClient client)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (client.SupportsSideQuestions != true) await Task.Delay(10, limit.Token);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AnswerAndAcknowledgementCanArriveInEitherOrderWithoutBecomingParentOutput(bool native, bool early)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        await Mount(peer, client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        Assert.Equal(native, client.PrivateSideReplies);
        Assert.Equal(native ? true : (bool?)null, client.SupportsSideQuestions);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        var request = await Ask(peer);
        var done = native ? PrivateCompletion() : Completion(1);
        if (early)
        {
            await peer.EventAsync(done);
            await Ping(peer, client);
            Assert.False(answer.IsCompleted);
        }
        await peer.ResultAsync(request, new { task_id = TaskId });
        if (!early) await peer.EventAsync(done);
        var result = await answer.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(new GatewaySideAnswer("chat", TaskId, Question, native ? "private answer" : "response"), result);
        Assert.DoesNotContain(Question, result.ToString());
        Assert.DoesNotContain(result.Text, result.ToString());
        Assert.True(client.SupportsSideQuestions);
        Assert.Equal(native, client.PrivateSideReplies);
        await peer.EventAsync(new { type = "message.delta", session_id = "chat", replay_epoch = "epoch",
            seq = native ? 1 : 2, execution_generation = 1, payload = new { text = "parent" } });
        Assert.Equal("parent", (await events.Reader.ReadAsync(Token)).Text);
        Assert.False(events.Reader.TryRead(out _));
        await Ping(peer, client);
    }

    [Fact]
    public async Task ConcurrentQuestionsRequireTheirOwnAcknowledgedTaskAndParentEvenWithIdenticalText()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        await Mount(peer, client, "other");
        var first = client.AskSideQuestionAsync("chat", Question, Token);
        var a = await Ask(peer);
        var second = client.AskSideQuestionAsync("chat", Question, Token);
        var b = await Ask(peer);
        var third = client.AskSideQuestionAsync("other", Question, Token);
        var c = await Ask(peer, "other");
        await peer.EventAsync(Completion(1, "btw_second", "second"));
        await peer.EventAsync(Completion(1, TaskId, "third", session: "other"));
        await peer.EventAsync(Completion(2, TaskId, "first"));
        await peer.ResultAsync(c, new { task_id = TaskId });
        await peer.ResultAsync(b, new { task_id = "btw_second" });
        await peer.ResultAsync(a, new { task_id = TaskId });
        Assert.Equal("first", (await first).Text);
        Assert.Equal("second", (await second).Text);
        Assert.Equal("third", (await third).Text);
        await Ping(peer, client);
    }

    [Fact]
    public async Task ReusedTaskIdsCannotReleaseAnotherAnswer()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var first = client.AskSideQuestionAsync("chat", Question, Token);
        await peer.ResultAsync(await Ask(peer), new { task_id = TaskId });
        await peer.EventAsync(Completion(1));
        Assert.Equal("response", (await first).Text);
        var second = client.AskSideQuestionAsync("chat", Question, Token);
        var request = await Ask(peer);
        await peer.EventAsync(Completion(2, answer: "duplicate"));
        await peer.ResultAsync(request, new { task_id = TaskId });
        await Assert.ThrowsAsync<GatewaySideQuestionException>(() => second);
        await Ping(peer, client);
    }

    [Fact]
    public async Task AnOldMountCannotStartAQuestionOnTheReplacementConnectionBeforeResubscription()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var reconnect = client.ReconnectAsync("new", Token);
        var next = await server.HandshakeAsync("new");
        var replay = await next.RequestAsync("session.events.since");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.AskSideQuestionAsync("chat", Question, Token));
        await next.ResultAsync(replay, new { replay_epoch = "epoch", latest_seq = 0, events = Array.Empty<object>() });
        await next.ReplySnapshotAsync(await next.RequestAsync("session.resume"));
        await reconnect;
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        await next.ResultAsync(await Ask(next), new { task_id = TaskId });
        await next.EventAsync(Completion(1));
        Assert.Equal("response", (await answer).Text);
        await Ping(next, client);
    }

    [Fact]
    public async Task AnUnrelatedArchiveCannotCancelTheWaitingSideQuestion()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        await peer.ResultAsync(await Ask(peer), new { task_id = TaskId });
        await peer.EventAsync(new { type = "session.updated", session_id = "chat", replay_epoch = "epoch",
            seq = 1, payload = new { session_id = "other", archived = true } });
        await peer.EventAsync(Completion(2));
        Assert.Equal("response", (await answer).Text);
        await Ping(peer, client);
    }

    [Fact]
    public async Task AParentGenerationChangeKeepsTheSideAnswerAndTheNewApprovalIndependent()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        await peer.ResultAsync(await Ask(peer), new { task_id = TaskId });
        await peer.EventAsync(new { type = "approval.request", session_id = "chat", execution_generation = 2, seq = 1, replay_epoch = "epoch",
            payload = new { prompt_id = "parent", execution_generation = 2, kind = "approval", choices = new[] { "once", "deny" }, command = "inspect" } });
        var approval = (await events.Reader.ReadAsync(Token)).Prompt!;
        var foreign = JsonSerializer.SerializeToNode(Completion(2, "btw_different"))!;
        foreign["execution_generation"] = 9;
        await peer.EventAsync(foreign);
        var original = JsonSerializer.SerializeToNode(Completion(3))!;
        original["execution_generation"] = 1;
        await peer.EventAsync(original);
        Assert.Equal("response", (await answer).Text);
        await peer.EventAsync(new { type = "message.delta", session_id = "chat", execution_generation = 2, seq = 4,
            replay_epoch = "epoch", payload = new { text = "still running" } });
        Assert.Equal("still running", (await events.Reader.ReadAsync(Token)).Text);
        var accept = client.RespondAsync(approval, "once", Token);
        var response = await peer.RequestAsync("approval.respond");
        Assert.Equal("parent", response.Params.String("prompt_id"));
        Assert.Equal(2L, response.Params.Long("execution_generation"));
        await peer.ResultAsync(response, new { status = "resolved", prompt_id = "parent" });
        await accept;
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("session")]
    [InlineData("stored")]
    [InlineData("profile")]
    [InlineData("profile-name")]
    [InlineData("owner")]
    [InlineData("authority")]
    [InlineData("subscription")]
    [InlineData("payload")]
    [InlineData("epoch")]
    [InlineData("question")]
    [InlineData("replay")]
    [InlineData("sequence")]
    [InlineData("native-no-sub")]
    [InlineData("native-authority")]
    public async Task ForeignOrReplayAnswersCannotBeClaimedByAnAcknowledgedTask(string fault)
    {
        bool native = fault.StartsWith("native-", StringComparison.Ordinal);
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        await Mount(peer, client);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        await peer.ResultAsync(await Ask(peer), new { task_id = TaskId });
        var bad = JsonSerializer.SerializeToNode(native ? PrivateCompletion(answer: "wrong") : Completion(1, answer: "wrong"))!;
        switch (fault)
        {
            case "task": bad["payload"]!["task_id"] = "btw_different"; break;
            case "session": bad["session_id"] = "foreign"; break;
            case "stored": bad["stored_session_id"] = "wrong"; break;
            case "profile": bad["profile_id"] = "someone-else"; break;
            case "profile-name": bad["profile"] = "other"; break;
            case "owner": bad["instance_id"] = "old-owner"; break;
            case "authority": bad["authority_epoch"] = 4; break;
            case "subscription": bad["subscription_id"] = "other"; break;
            case "payload": bad["payload"]!["session_id"] = "foreign"; break;
            case "epoch": bad["replay_epoch"] = "old"; break;
            case "question": bad["payload"]!["question"] = "different"; break;
            case "replay": bad["replayed"] = true; break;
            case "sequence": bad.AsObject().Remove("seq"); break;
            case "native-no-sub": bad.AsObject().Remove("subscription_id"); break;
            case "native-authority": bad["authority_epoch"] = 1; break;
        }
        await peer.EventAsync(bad);
        await peer.EventAsync(native ? PrivateCompletion(answer: "owned") : Completion(2, answer: "owned"));
        Assert.Equal("owned", (await answer.WaitAsync(TimeSpan.FromSeconds(10), Token)).Text);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("profile")]
    [InlineData("question")]
    [InlineData("session")]
    [InlineData("instance")]
    [InlineData("authority")]
    [InlineData("subscription")]
    [InlineData("missing")]
    public async Task AForeignOrInvalidReceiptDoesNotReleaseAnEarlyCompletion(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        var request = await Ask(peer);
        await peer.EventAsync(Completion(1));
        var receipt = new JsonObject { ["task_id"] = TaskId };
        switch (fault)
        {
            case "task": receipt["task_id"] = "bg_261a4e"; break;
            case "profile": receipt["profile_id"] = "wrong"; break;
            case "question": receipt["question"] = "other"; break;
            case "session": receipt["session_id"] = "other"; break;
            case "instance": receipt["instance_id"] = "another-owner"; break;
            case "authority": receipt["authority_epoch"] = 999; break;
            case "subscription": receipt["subscription_id"] = "another"; break;
            case "missing": receipt.Remove("task_id"); break;
        }
        await peer.ResultAsync(request, receipt);
        var error = await Assert.ThrowsAsync<GatewaySideQuestionException>(() => answer);
        Assert.Null(error.TaskId);
        Assert.DoesNotContain(Question, error.Message);
        Assert.Contains("may still be working", error.Message);
        Assert.Null(client.SupportsSideQuestions);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("error")]
    [InlineData("oversized")]
    [InlineData("bytes")]
    [InlineData("control")]
    public async Task FailedOrUnusableAnswersDoNotExposeRemoteDiagnosticText(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        await peer.ResultAsync(await Ask(peer), new { task_id = TaskId });
        string text = fault switch
        {
            "empty" => " ",
            "error" => "error: private operator details",
            "oversized" => new string('x', 16385),
            "bytes" => new string('界', 11000),
            _ => "private\0"
        };
        await peer.EventAsync(Completion(1, answer: text));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => answer);
        Assert.DoesNotContain("private", error.Message);
        Assert.DoesNotContain(Question, error.Message);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(-32601, "unknown_method", false)]
    [InlineData(4001, "permission_denied", null)]
    [InlineData(4001, "dispatch_paused", null)]
    [InlineData(4001, "side_question_busy", null)]
    public async Task ExplicitRefusalDoesNotSendAnyOtherRequest(int code, string reason, bool? expected)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        var call = await Ask(peer);
        await peer.SendAsync(new { jsonrpc = "2.0", id = call.Id, error = new { code, message = reason } });
        Assert.Equal(reason, (await Assert.ThrowsAsync<GatewayRpcException>(() => answer)).Message);
        Assert.Equal(expected, client.SupportsSideQuestions);
        Assert.False(client.PrivateSideReplies);
        await Ping(peer, client);
    }

    [Fact]
    public async Task PlainTextValidationNoImplicitAttachmentExpansionAndNoUnmountedCalls()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.AskSideQuestionAsync("chat", Question, Token));
        await Mount(peer, client);
        foreach (var question in new[] { " ", "\0", "@file:note.md", "go\n@file:note.md", "go\r\n  @FILE:note.md",
            new string('x', 4001), new string('界', 3000), "\uD800" })
            await Assert.ThrowsAsync<ArgumentException>(() => client.AskSideQuestionAsync("chat", question, Token));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.AskSideQuestionAsync("chat", Question, cancelled.Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectNeverReplaysTheRequestOrReleasesAFormerConnectionsAnswer(bool acknowledged)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        var request = await Ask(peer);
        if (acknowledged)
        {
            await peer.ResultAsync(request, new { task_id = TaskId });
            await Admitted(client);
        }
        else
        {
            // The answer alone is insufficient even if it matches the question.
            await peer.EventAsync(Completion(1));
            await Ping(peer, client);
        }
        peer.Abort();
        var error = await Assert.ThrowsAsync<GatewaySideQuestionException>(() => answer.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(acknowledged ? TaskId : null, error.TaskId);
        Assert.Equal("chat", error.SessionId);
        Assert.Contains("may still be working", error.Message);
        Assert.Contains("will not resubmit", error.Message);
        var reconnect = client.ReconnectAsync("new", Token);
        var next = await server.HandshakeAsync("new", instance: "new-instance");
        var replay = await next.RequestAsync("session.events.since");
        await next.ResultAsync(replay, new { replay_epoch = "epoch", latest_seq = 2,
            events = new[] { Completion(1), Completion(2, answer: "late") } });
        await next.ReplySnapshotAsync(await next.RequestAsync("session.resume"), sequence: 2);
        await reconnect;
        Assert.Equal("session.snapshot", (await events.Reader.ReadAsync(Token)).Type);
        Assert.False(events.Reader.TryRead(out _));
        Assert.Null(client.SupportsSideQuestions);
        await Ping(next, client);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("detach")]
    [InlineData("archive")]
    [InlineData("close")]
    public async Task ALostMountEndsTheWaitEvenIfTheOwnerNeverCompletes(string change)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        await peer.ResultAsync(await Ask(peer), new { task_id = TaskId });
        await Admitted(client);
        switch (change)
        {
            case "replace": await Mount(peer, client); break;
            case "detach":
                var detached = client.DetachAsync("chat", Token);
                await peer.ResultAsync(await peer.RequestAsync("session.detach"), new { detached = true, subscription_id = "private-sub" });
                await detached;
                break;
            case "archive":
                await peer.EventAsync(new { type = "session.updated", session_id = "chat", replay_epoch = "epoch",
                    seq = 1, payload = new { session_id = "chat", archived = true } });
                break;
            case "close": await client.DisposeAsync(); break;
        }
        var error = await Assert.ThrowsAsync<GatewaySideQuestionException>(() => answer.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(TaskId, error.TaskId);
        if (change != "close") await Ping(peer, client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalCancellationDoesNotInterruptTheParentOrMisattributeALateAnswer(bool acknowledged)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var answer = client.AskSideQuestionAsync("chat", Question, cancel.Token);
        var request = await Ask(peer);
        if (acknowledged)
        {
            await peer.ResultAsync(request, new { task_id = TaskId });
            await Admitted(client);
        }
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Contains("may still be working", error.Message);
        var current = client.AskSideQuestionAsync("chat", Question, Token);
        var second = await Ask(peer);
        await peer.EventAsync(Completion(1, answer: "unwanted"));
        if (!acknowledged) await peer.ResultAsync(request, new { task_id = TaskId });
        await peer.ResultAsync(second, new { task_id = "btw_new" });
        await peer.EventAsync(Completion(2, task: "btw_new", answer: "accepted"));
        Assert.Equal("accepted", (await current).Text);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATimeoutBeforeOrAfterAcknowledgementLeavesTheChatUsableAndNeverRetries(bool acknowledged)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient { SideQuestionTimeout = TimeSpan.FromSeconds(1) };
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var answer = client.AskSideQuestionAsync("chat", Question, Token);
        var request = await Ask(peer);
        if (acknowledged) await peer.ResultAsync(request, new { task_id = TaskId });
        var error = await Assert.ThrowsAsync<GatewaySideQuestionException>(() => answer.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(acknowledged ? TaskId : null, error.TaskId);
        Assert.Contains("will not resubmit", error.Message);
        await Ping(peer, client);
    }
}
