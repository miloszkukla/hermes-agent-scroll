using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hermes.Gateway.Tests;

public sealed class BackgroundTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;
    const string Shared = "bg_261a4e";
    const string Private = "bg_0123456789abcdef0123456789abcdef";
    const string Prompt = "Inspect this project 👋";

    static async Task<Peer> Connect(TestGateway server, GatewayClient client, bool native = false, bool review = true,
        bool disabled = false, string profile = "default")
    {
        var open = client.ConnectAsync(server.Endpoint, "ticket", Token);
        var peer = await server.HandshakeAsync("ticket", profile, sideQuestions: disabled, background: native, review: review);
        await open;
        return peer;
    }

    static object Snapshot(string session = "chat", string? cwd = "/workspace", string source = "gui",
        string profile = "default", string? name = "demo", string subscription = "private-sub") => new
    {
        session_id = session, authority_epoch = 3, subscription_id = subscription, replay_epoch = "epoch",
        last_sequence = 0, execution_generation = 1, revision = 2, running = false, messages_omitted = true,
        info = new { source, cwd, profile_id = profile, profile_name = name }
    };

    static async Task Mount(Peer peer, GatewayClient client, object? snapshot = null, string session = "chat")
    {
        var mounting = client.ResumeSummaryAsync(session, Token);
        var request = await peer.RequestAsync("session.resume");
        Assert.Equal(session, request.Params.String("session_id"));
        await peer.ResultAsync(request, snapshot ?? Snapshot(session));
        await mounting;
    }

    static async Task<Request> Start(Peer peer, bool native = false, string? mode = null, string text = Prompt)
    {
        var request = await peer.RequestAsync("prompt.background");
        Assert.Equal("chat", request.Params.String("session_id"));
        Assert.Equal(text, request.Params.String("text"));
        Assert.Equal(mode, request.Params.String("mode"));
        Assert.Equal(native ? "private-sub" : null, request.Params.String("subscription_id"));
        Assert.Equal(native ? 4 : 2, request.Params.EnumerateObject().Count());
        return request;
    }

    static object Completion(int seq = 1, string task = Shared, string text = "answer", bool silent = false) => new
    {
        type = "background.complete", session_id = "chat", replay_epoch = "epoch", seq,
        payload = new { task_id = task, text, silent }
    };

    static object PrivateCompletion(string mode = "background", string text = "answer", string task = Private) => new
    {
        type = "background.complete", session_id = "chat", replay_epoch = "epoch",
        authority_epoch = 3, subscription_id = "private-sub", payload = new { task_id = task, mode, text }
    };

    static async Task Ping(Peer peer, GatewayClient client)
    {
        var ping = client.RequestAsync("ping", cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("ping"), new { ok = true });
        Assert.True((await ping).Flag("ok"));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task AnswerAndAcknowledgementMatchWithEitherOrderAndDoNotEnterTheParent(bool native, bool early, bool review)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        await Mount(peer, client);
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        Assert.Equal(native ? true : (bool?)null, client.SupportsBackgroundTasks);
        Assert.Equal(native, client.SupportsBackgroundReview);
        Assert.Equal(native, client.PrivateBackgroundReplies);
        string? mode = review ? "review" : native ? "background" : null;
        var id = native ? Private : Shared;
        var request = client.PrepareBackground("chat", review ? "" : Prompt, review);
        Assert.Equal(native, request.CanCancel);
        Assert.Equal(native, request.PrivateReply);
        Assert.Equal("demo", request.Profile);
        Assert.Equal("/workspace", request.Workspace);
        Assert.Equal(server.Endpoint.GetLeftPart(UriPartial.Authority), request.Endpoint);
        Assert.Equal(client.ConnectionScope[..12], request.Scope);
        Assert.DoesNotContain(Prompt, request.ToString());
        var admitted = new List<string>();
        var pending = client.RunBackgroundAsync(request, Token, admitted.Add);
        var call = await Start(peer, native, mode, request.Text);
        var completion = native ? PrivateCompletion(mode!) : Completion();
        if (early)
        {
            await peer.EventAsync(completion);
            await Ping(peer, client);
            Assert.False(pending.IsCompleted);
            Assert.Empty(admitted);
        }
        await peer.ResultAsync(call, native ? new { task_id = id, mode } : new { task_id = id });
        if (!early) await peer.EventAsync(completion);
        Assert.Equal(new GatewayBackgroundAnswer("chat", id, "answer", false, review, native), await pending);
        Assert.Equal([id], admitted);
        Assert.True(client.SupportsBackgroundTasks);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunBackgroundAsync(request, Token));
        await peer.EventAsync(new { type = "message.delta", session_id = "chat", seq = native ? 1 : 2,
            execution_generation = 1, replay_epoch = "epoch", payload = new { text = "parent" } });
        var item = await events.Reader.ReadAsync(Token);
        Assert.Equal("message.delta", item.Type);
        Assert.Equal("parent", item.Text);
        await Ping(peer, client);
    }

    [Fact]
    public async Task ConsentShowsTheOriginAndNoTicketPathOrProfileHome()
    {
        await using var server = await TestGateway.StartAsync(prefix: "/internal/route");
        await using var client = new GatewayClient();
        const string home = "/home/person/private-home";
        var peer = await Connect(server, client, profile: home);
        await Mount(peer, client, Snapshot(cwd: "https://operator:secret@remote", profile: home, name: "hidden\u202edemo"));
        var consent = client.PrepareBackground("chat", Prompt);
        Assert.DoesNotContain("private-home", consent.Profile);
        Assert.DoesNotContain("hidden", consent.Profile);
        Assert.DoesNotContain("/internal", consent.Endpoint);
        Assert.DoesNotContain("ticket", consent.Endpoint);
        Assert.Null(consent.Workspace);
        Assert.DoesNotContain("Inspect", JsonSerializer.Serialize(consent));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("disabled")]
    [InlineData("missing_review")]
    [InlineData("source")]
    [InlineData("no_workspace")]
    public async Task RefuseUnsupportedReviewsAndAbsentNativeWorkspacesBeforeSending(string reason)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, reason is not ("main" or "disabled"), reason != "missing_review",
            disabled: reason == "disabled");
        await Mount(peer, client, Snapshot(cwd: reason == "no_workspace" ? null : "/workspace",
            source: reason == "source" ? "automated" : "gui"));
        Assert.Throws<NotSupportedException>(() => client.PrepareBackground("chat", "", review: true));
        if (reason is "disabled" or "source" or "no_workspace")
            Assert.Throws<NotSupportedException>(() => client.PrepareBackground("chat", Prompt));
        if (reason == "disabled") Assert.False(client.SupportsBackgroundTasks);
        if (reason == "main")
        {
            var request = client.PrepareBackground("chat", Prompt);
            await Assert.ThrowsAsync<NotSupportedException>(() => client.CancelBackgroundAsync(request, Shared, Token));
        }
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\0text")]
    [InlineData("bad\u202etext")]
    [InlineData("Include @file:notes.md")]
    [InlineData("Inspect (@folder:src)")]
    [InlineData("See below\r\n  @file:secret")]
    [InlineData("too long")]
    [InlineData("many bytes")]
    public async Task TextOnlyInputHasLimitsAndNeverExpandsFiles(string input)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        await Mount(peer, client);
        var text = input switch { "too long" => new string('x', 4001), "many bytes" => new string('界', 3000), _ => input };
        Assert.Throws<ArgumentException>(() => client.PrepareBackground("chat", text));
        await Ping(peer, client);
    }

    [Fact]
    public async Task MainBroadcastRequiresTheAcknowledgedTaskAndSuppressesSilentContent()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var received = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => received.Writer.TryWrite(ev);
        var waiting = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        var start = await Start(peer);
        await peer.EventAsync(Completion(1, "bg_111111", "some other viewer"));
        await peer.EventAsync(Completion(2, text: "silent marker", silent: true));
        await peer.ResultAsync(start, new { task_id = Shared });
        var result = await waiting;
        Assert.True(result.Silent);
        Assert.Empty(result.Text);
        Assert.False(result.PrivateReply);
        await peer.EventAsync(Completion(3, text: "late duplicate"));
        await peer.EventAsync(new { type = "message.start", replay_epoch = "epoch", session_id = "chat", seq = 4,
            execution_generation = 2, payload = new { user_text = "real turn" } });
        Assert.Equal("message.start", (await received.Reader.ReadAsync(Token)).Type);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("subscription_id")]
    [InlineData("authority_epoch")]
    [InlineData("replay_epoch")]
    [InlineData("instance_id")]
    [InlineData("session_id")]
    [InlineData("profile_id")]
    [InlineData("profile_name")]
    [InlineData("stored_session_id")]
    [InlineData("replayed")]
    [InlineData("mode")]
    [InlineData("sequence")]
    [InlineData("task_id")]
    [InlineData("payload_profile")]
    [InlineData("private_btw")]
    public async Task PrivateReviewIgnoresBroadcastsAndForeignReplies(string invalid)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        await Mount(peer, client);
        var request = client.PrepareBackground("chat", Prompt, review: true);
        var wait = client.RunBackgroundAsync(request, Token);
        await peer.ResultAsync(await Start(peer, true, "review"), new { task_id = Private, mode = "review" });
        var other = JsonSerializer.SerializeToNode(PrivateCompletion("review", "belongs elsewhere"))!;
        switch (invalid)
        {
            case "mode": other["payload"]!["mode"] = "background"; break;
            case "sequence": other["seq"] = 1; break;
            case "payload_profile": other["payload"]!["profile_id"] = "foreign"; break;
            case "private_btw":
                other["type"] = "btw.complete";
                other["payload"]!["question"] = Prompt;
                break;
            case "task_id": other["payload"]!["task_id"] = "bg_11111111111111111111111111111111"; break;
            case "replayed": other[invalid] = true; break;
            case "authority_epoch": other[invalid] = 4; break;
            default: other[invalid] = "foreign"; break;
        }
        await peer.EventAsync(other);
        await Ping(peer, client);
        Assert.False(wait.IsCompleted);
        await peer.EventAsync(PrivateCompletion("review"));
        Assert.Equal("answer", (await wait).Text);
    }

    [Fact]
    public async Task NativeStopIsBoundToOneLiveTaskAndCannotBeReplayedOrRoutedToTheParent()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        await Mount(peer, client);
        var request = client.PrepareBackground("chat", Prompt);
        var second = client.PrepareBackground("chat", Prompt);
        var admitted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = client.RunBackgroundAsync(request, Token, task => admitted.TrySetResult(task));
        var call = await Start(peer, true, "background");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CancelBackgroundAsync(request, Private, Token));
        await peer.ResultAsync(call, new { task_id = Private, mode = "background" });
        Assert.Equal(Private, await admitted.Task.WaitAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CancelBackgroundAsync(second, Private, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CancelBackgroundAsync(request, "other", Token));
        var stop = client.CancelBackgroundAsync(request, Private, Token);
        var cancel = await peer.RequestAsync("prompt.cancel_background");
        Assert.Equal(Private, cancel.Params.String("task_id"));
        Assert.Equal("chat", cancel.Params.String("session_id"));
        Assert.Equal("private-sub", cancel.Params.String("subscription_id"));
        Assert.Equal(3, cancel.Params.EnumerateObject().Count());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CancelBackgroundAsync(request, Private, Token));
        await peer.ResultAsync(cancel, new { task_id = Private, cancelled = true });
        Assert.True(await stop);
        var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Contains("confirmed cancellation", stopped.Message);
        await peer.EventAsync(PrivateCompletion());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CancelBackgroundAsync(request, Private, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("wrong_id")]
    [InlineData("not_found")]
    [InlineData("late")]
    public async Task AFailedOrLateStopCannotEraseTheResultOrConfirmCancellation(string kind)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        await Mount(peer, client);
        var request = client.PrepareBackground("chat", Prompt);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = client.RunBackgroundAsync(request, Token, _ => admitted.TrySetResult());
        await peer.ResultAsync(await Start(peer, true, "background"), new { task_id = Private, mode = "background" });
        await admitted.Task.WaitAsync(Token);
        var stop = client.CancelBackgroundAsync(request, Private, Token);
        var cancel = await peer.RequestAsync("prompt.cancel_background");
        if (kind == "not_found")
        {
            await peer.SendAsync(new { jsonrpc = "2.0", id = cancel.Id, error = new { code = -32004, message = "not_found" } });
            await Assert.ThrowsAsync<GatewayRpcException>(() => stop);
        }
        else if (kind == "wrong_id")
        {
            await peer.ResultAsync(cancel, new { task_id = Shared, cancelled = true });
            var problem = await Assert.ThrowsAsync<GatewayBackgroundException>(() => stop);
            Assert.Equal(Private, problem.TaskId);
        }
        await peer.EventAsync(PrivateCompletion());
        Assert.Equal("answer", (await wait).Text);
        if (kind == "late")
        {
            await peer.ResultAsync(cancel, new { task_id = Private, cancelled = true });
            Assert.False(await stop);
        }
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellingTheLocalWaitNeverIssuesARemoteAction(bool native, bool admitted)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        await Mount(peer, client);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = client.PrepareBackground("chat", Prompt);
        var wait = client.RunBackgroundAsync(request, cancel.Token, _ => ack.TrySetResult());
        var call = await Start(peer, native, native ? "background" : null);
        if (admitted)
        {
            await peer.ResultAsync(call, native ? new { task_id = Private, mode = "background" } : new { task_id = Shared });
            await ack.Task.WaitAsync(Token);
        }
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Contains("may still run", error.Message);
        await peer.EventAsync(native ? PrivateCompletion() : Completion());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunBackgroundAsync(request, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectingAfterLossCannotResubmitOrReusePriorConsent(bool acknowledged)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var reviewed = client.PrepareBackground("chat", Prompt);
        var notSent = client.PrepareBackground("chat", Prompt);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = client.RunBackgroundAsync(reviewed, Token, _ => admitted.TrySetResult());
        var call = await Start(peer);
        if (acknowledged)
        {
            await peer.ResultAsync(call, new { task_id = Shared });
            await admitted.Task.WaitAsync(Token);
        }
        peer.Abort();
        var lost = await Assert.ThrowsAsync<GatewayBackgroundException>(() => wait);
        Assert.Equal(acknowledged ? Shared : null, lost.TaskId);
        Assert.Contains("will not resubmit", lost.Message);
        var reconnect = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh");
        await next.ResultAsync(await next.RequestAsync("session.events.since"), new
        {
            replay_epoch = "epoch", latest_seq = 1, truncated = false, more = false, events = new[] { Completion() }
        });
        await next.ResultAsync(await next.RequestAsync("session.resume"), Snapshot());
        await reconnect;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunBackgroundAsync(notSent, Token));
        await Ping(next, client);
    }

    [Theory]
    [InlineData("detach")]
    [InlineData("resume")]
    [InlineData("archive")]
    public async Task ParentChangesRetireBothUnsentConsentAndActiveWaits(string change)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        await Mount(peer, client);
        var unused = client.PrepareBackground("chat", Prompt);
        var pending = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        await Start(peer, true, "background");
        Task? mounting = null;
        Request? request = null;
        if (change == "archive")
            await peer.EventAsync(new { type = "session.updated", session_id = "chat", seq = 1, replay_epoch = "epoch",
                payload = new { archived = true } });
        else
        {
            mounting = change == "resume" ? client.ResumeSummaryAsync("chat", Token) : client.DetachAsync("chat", Token);
            request = await peer.RequestAsync("session." + change);
        }
        await Assert.ThrowsAsync<GatewayBackgroundException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunBackgroundAsync(unused, Token));
        if (request != null)
        {
            await peer.ResultAsync(request, change == "resume" ? Snapshot() : new { detached = true, subscription_id = "private-sub" });
            await mounting!;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunBackgroundAsync(unused, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParentCanAdvanceWhileASideQuestionAndTaskRunIndependently(bool native)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        await Mount(peer, client);
        var answer = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        var call = await Start(peer, native, native ? "background" : null);
        var side = client.AskSideQuestionAsync("chat", Prompt, Token);
        await peer.ResultAsync(await peer.RequestAsync("prompt.btw"), new { task_id = "btw_261a4e" });
        await peer.EventAsync(new { type = "message.start", replay_epoch = "epoch", session_id = "chat", seq = 1,
            execution_generation = 2, payload = new { user_text = "another turn" } });
        await peer.EventAsync(new { type = "btw.complete", replay_epoch = "epoch", session_id = "chat", seq = 2,
            payload = new { task_id = "btw_261a4e", question = Prompt, text = "independent" } });
        Assert.Equal("independent", (await side).Text);
        await peer.EventAsync(native ? PrivateCompletion() : Completion(3));
        await peer.ResultAsync(call, native ? new { task_id = Private, mode = "background" } : new { task_id = Shared });
        Assert.Equal("answer", (await answer).Text);
        await Ping(peer, client);
    }

    [Fact]
    public async Task UnsupportedOwnerIsRememberedAndNeverReceivesAnotherTask()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var spare = client.PrepareBackground("chat", Prompt);
        var wait = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        var request = await Start(peer);
        await peer.SendAsync(new { jsonrpc = "2.0", id = request.Id, error = new { code = -32601, message = "unknown_method" } });
        await Assert.ThrowsAsync<NotSupportedException>(() => wait);
        Assert.False(client.SupportsBackgroundTasks);
        Assert.Throws<NotSupportedException>(() => client.PrepareBackground("chat", Prompt));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.RunBackgroundAsync(spare, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("empty")]
    [InlineData("control")]
    [InlineData("size")]
    [InlineData("bytes")]
    [InlineData("silent")]
    public async Task NeverExposePrivateErrorsInvalidOrOversizedAnswers(string kind)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var wait = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        await peer.ResultAsync(await Start(peer), new { task_id = Shared });
        string text = kind switch
        {
            "error" => " ERROR: private owner information", "empty" => " ", "control" => "private\0",
            "size" => new string('x', 16385), "bytes" => new string('字', 11000), _ => "private"
        };
        var data = JsonSerializer.SerializeToNode(Completion(text: text))!;
        if (kind == "silent") data["payload"]!["silent"] = "true";
        await peer.EventAsync(data);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => wait);
        Assert.DoesNotContain("private", failure.Message);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("task_id")]
    [InlineData("profile_id")]
    [InlineData("instance_id")]
    [InlineData("subscription_id")]
    [InlineData("replay_epoch")]
    public async Task MalformedAdmissionNeverClaimsAnEarlyNativeCompletion(string field)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        await Mount(peer, client);
        var request = client.PrepareBackground("chat", Prompt);
        var wait = client.RunBackgroundAsync(request, Token);
        var call = await Start(peer, true, "background");
        await peer.EventAsync(PrivateCompletion());
        var reply = new JsonObject { ["task_id"] = Private, ["mode"] = "background" };
        reply[field] = field == "task_id" ? Shared : "foreign";
        await peer.ResultAsync(call, reply);
        var uncertain = await Assert.ThrowsAsync<GatewayBackgroundException>(() => wait);
        Assert.Null(uncertain.TaskId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunBackgroundAsync(request, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task ConcurrentMainRequestsWithTheSameTextUseTheAcknowledgedIdOnly()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var first = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        var firstCall = await Start(peer);
        var second = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        var secondCall = await Start(peer);
        await peer.EventAsync(Completion(1, "bg_fedcba", "second result"));
        await peer.EventAsync(Completion(2, Shared, "first result"));
        await peer.ResultAsync(secondCall, new { task_id = "bg_fedcba" });
        await peer.ResultAsync(firstCall, new { task_id = Shared });
        Assert.Equal("first result", (await first).Text);
        Assert.Equal("second result", (await second).Text);
        var reused = client.RunBackgroundAsync(client.PrepareBackground("chat", Prompt), Token);
        await peer.ResultAsync(await Start(peer), new { task_id = Shared });
        await Assert.ThrowsAsync<GatewayBackgroundException>(() => reused);
        await Ping(peer, client);
    }

    [Fact]
    public async Task ConsentCannotMoveAcrossTwoClientsWithIdenticalOwnerAndSubscriptionMetadata()
    {
        await using var server = await TestGateway.StartAsync();
        await using var first = new GatewayClient();
        await using var second = new GatewayClient();
        var peer = await Connect(server, first, native: true);
        var other = await Connect(server, second, native: true);
        await Mount(peer, first);
        await Mount(other, second);
        var request = first.PrepareBackground("chat", Prompt);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.RunBackgroundAsync(request, Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            first.RunBackgroundAsync(request, new CancellationToken(canceled: true)));
        var wait = first.RunBackgroundAsync(request, Token);
        var start = await Start(peer, true, "background");
        await other.EventAsync(PrivateCompletion(text: "other client"));
        await peer.ResultAsync(start, new { task_id = Private, mode = "background" });
        await Ping(other, second);
        await peer.EventAsync(PrivateCompletion());
        Assert.Equal("answer", (await wait).Text);
    }

    [Fact]
    public async Task ErrorInNotificationCannotLoseTheAdmittedIdOrAllowReuse()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await Mount(peer, client);
        var request = client.PrepareBackground("chat", Prompt);
        var wait = client.RunBackgroundAsync(request, Token, _ => throw new InvalidOperationException("private detail"));
        await peer.ResultAsync(await Start(peer), new { task_id = Shared });
        var failure = await Assert.ThrowsAsync<GatewayBackgroundException>(() => wait);
        Assert.Equal(Shared, failure.TaskId);
        Assert.DoesNotContain("private detail", failure.ToString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunBackgroundAsync(request, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task ATimeoutPreservesTheAdmissionIdButCannotConsumeAPriorOrReplayedAnswer()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient { BackgroundTimeout = TimeSpan.FromSeconds(2) };
        var peer = await Connect(server, client);
        await Mount(peer, client);
        await peer.EventAsync(Completion());
        await Ping(peer, client);
        var request = client.PrepareBackground("chat", Prompt);
        var wait = client.RunBackgroundAsync(request, Token);
        await peer.ResultAsync(await Start(peer), new { task_id = Shared });
        await peer.EventAsync(Completion());
        var timeout = await Assert.ThrowsAsync<GatewayBackgroundException>(() => wait);
        Assert.Equal(Shared, timeout.TaskId);
        await peer.EventAsync(Completion(2));
        await Ping(peer, client);
    }
}
