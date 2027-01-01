using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using static Hermes.Gateway.GatewayControlAction;

namespace Hermes.Gateway.Tests;

public sealed partial class SessionControlTests
{
    const string Continuation = "Continue 👋\nCheck the résumé.";
    // Python len(prompt) counts Unicode scalars, and the digest is over UTF-8 bytes.
    const string ResumeToken = "1700000000.123456:1700000120.123456:28:ff2c4599238f8afa61c919e3fb6eb93aff31303c4f9ddd25c787c78778cd7308";

    static JsonNode Resumed()
    {
        var cards = JsonSerializer.SerializeToNode(Cards("resumed"))!;
        cards["goal"]!.AsObject().Remove("wait_barrier");
        return cards;
    }

    static async Task<GatewayControlResult> Review(Peer peer, GatewayClient client,
        Action<JsonNode>? edit = null, GatewayControlAction action = GoalResume)
    {
        var start = Cards(status: action == GoalResume ? "paused" : "active");
        var snapshot = await Read(peer, client, start);
        var command = client.ApplyControlAsync(snapshot, action, cancellationToken: Token);
        await ReplyRead(peer, start);
        var sent = await peer.RequestAsync("session.control");
        var reply = JsonSerializer.SerializeToNode(Reply(Resumed(), send: true))!;
        reply["dispatch"]!["message"] = Continuation;
        reply["goal_resume"] = ResumeToken;
        edit?.Invoke(reply);
        await peer.ResultAsync(sent, reply);
        return await command;
    }

    static object Admission(string id, string profile = "default") => new
    {
        @ref = new { session_id = "chat", profile_id = profile },
        admission_id = id, status = "queued", execution_generation = 1
    };

    [Fact]
    public async Task OrdinarySubmissionsAttachmentsAndQueueActionsRemainSeparateFromAReviewedResult()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var reviewed = await Review(peer, client);
        async Task<GatewayReceipt> Ordinary(Task<GatewayReceipt> submit, string input, string method = "prompt.submit")
        {
            var request = await peer.RequestAsync(method);
            Assert.False(request.Params.TryGetProperty("goal_resume", out _));
            Assert.Equal(input, request.Params.GetProperty("text").GetString());
            await peer.ResultAsync(request, Admission(input));
            var receipt = await submit;
            Assert.True(client.CanSubmitGoalResume(reviewed));
            return receipt;
        }

        var queued = await Ordinary(client.SubmitAsync("chat", "first", cancellationToken: Token), "first");
        var image = client.SubmitImagesAsync("chat", "second", [new("example.png", "image/png", "YQ==")],
            cancellationToken: Token);
        var attach = await peer.RequestAsync("image.attach_bytes");
        Assert.False(attach.Params.TryGetProperty("goal_resume", out _));
        await peer.ResultAsync(attach, new { path = "staged.png", mime = "image/png" });
        await Ordinary(image, "second");
        await Ordinary(client.ReplaceQueuedAsync(queued, "third", cancellationToken: Token), "third", "prompt.replace_queued");
        var release = client.ResumeQueueAsync("chat", Token);
        var request = await peer.RequestAsync("prompt.resume_queue");
        Assert.Single(request.Params.EnumerateObject());
        await peer.ResultAsync(request, new { @ref = new { session_id = "chat", profile_id = "default" } });
        await release;
        Assert.True(client.CanSubmitGoalResume(reviewed));
        await Ping(peer, client);
    }

    [Fact]
    public async Task AnExplicitContinuationCannotLiftAKnownHoldOrOneReceivedDuringItsFreshRead()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var mount = client.ResumeAsync("chat", Token);
        await peer.ResultAsync(await peer.RequestAsync("session.resume"), new
        {
            session_id = "chat", stored_session_id = "chat", subscription_id = "sub", replay_epoch = "epoch",
            last_sequence = 0, execution_generation = 1, revision = 4, running = false, queue_held = true,
            info = new { title = "A conversation", profile_id = "default" }
        });
        Assert.True((await mount).QueueHeld);
        var reviewed = await Review(peer, client);
        Assert.False(client.CanSubmitGoalResume(reviewed));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitGoalResumeAsync(reviewed, Token));
        var events = Channel.CreateUnbounded<GatewayEvent>();
        client.Received += ev => events.Writer.TryWrite(ev);
        Task Hold(bool held, int seq) => peer.EventAsync(new { type = "session.info", session_id = "chat",
            replay_epoch = "epoch", seq, payload = new { queue_held = held } });
        await Hold(false, 1);
        Assert.False((await events.Reader.ReadAsync(Token)).QueueHeld);
        Assert.True(client.CanSubmitGoalResume(reviewed));
        var submit = client.SubmitGoalResumeAsync(reviewed, Token);
        var check = await peer.RequestAsync("session.control.read");
        await Hold(true, 2);
        await peer.ResultAsync(check, new { control = Resumed() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => submit);
        Assert.False(client.CanSubmitGoalResume(reviewed));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("fresh-read")]
    [InlineData("push")]
    [InlineData("remount")]
    [InlineData("client")]
    public async Task AContinuationExpiresOutsideTheReviewedCardAndMount(string reason)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var reviewed = await Review(peer, client);
        Assert.True(client.CanSubmitGoalResume(reviewed));
        if (reason == "client")
        {
            await using var other = new GatewayClient();
            var second = await server.ConnectAsync(other);
            await second.MountAsync(other);
            var otherReview = await Review(second, other);
            Assert.False(other.CanSubmitGoalResume(reviewed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.SubmitGoalResumeAsync(reviewed, Token));
            Assert.True(other.CanSubmitGoalResume(otherReview));
            await Ping(second, other);
            return;
        }
        if (reason == "fresh-read")
        {
            var submit = client.SubmitGoalResumeAsync(reviewed, Token);
            await ReplyRead(peer, Cards("replacement"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => submit);
        }
        if (reason == "push")
        {
            var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Received += ev => { if (ev.Control != null) updated.TrySetResult(); };
            await Push(peer, Cards("replacement"), 1);
            await updated.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        if (reason == "remount")
        {
            await peer.MountAsync(client);
            await Read(peer, client, Resumed());
        }
        Assert.False(client.CanSubmitGoalResume(reviewed));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitGoalResumeAsync(reviewed, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("disconnect")]
    [InlineData("wrong-receipt")]
    public async Task AnUncertainSubmissionSpendsTheDispatchAndNeverRetriesOnReconnect(string failure)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var reviewed = await Review(peer, client);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var submit = client.SubmitGoalResumeAsync(reviewed, stop.Token);
        await ReplyRead(peer, Resumed());
        var sent = await peer.RequestAsync("prompt.submit");
        string? id = sent.Params.GetProperty("submission_id").GetString();
        if (failure == "cancel")
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => submit);
            await peer.ResultAsync(sent, Admission("committed"));
            await Ping(peer, client);
        }
        else
        {
            if (failure == "disconnect") peer.Abort();
            else await peer.ResultAsync(sent, Admission("other-chat", "other-owner"));
            var error = await Assert.ThrowsAsync<GatewaySubmissionException>(() => submit);
            Assert.Equal(id, error.SubmissionId);
            Assert.DoesNotContain(ResumeToken, error.ToString());
            Assert.DoesNotContain(Continuation, error.ToString());
        }
        Assert.False(client.CanSubmitGoalResume(reviewed));
        var reconnect = client.ReconnectAsync("new", Token);
        var next = await server.HandshakeAsync("new");
        var gap = await next.RequestAsync("session.events.since");
        await next.ResultAsync(gap, new { replay_epoch = "epoch", truncated = true, snapshot_required = true });
        await next.ReplySnapshotAsync(await next.RequestAsync("session.resume"));
        await reconnect;
        await Read(next, client, Resumed());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitGoalResumeAsync(reviewed, Token));
        await Ping(next, client);
    }

    [Fact]
    public async Task CancellingOnlyTheFreshReadLeavesAnExplicitChoiceAndTheOwnerRefusalSpendsIt()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var reviewed = await Review(peer, client);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = client.SubmitGoalResumeAsync(reviewed, stop.Token);
        var preflight = await peer.RequestAsync("session.control.read");
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await peer.ResultAsync(preflight, new { control = Resumed() });
        await Ping(peer, client);
        Assert.True(client.CanSubmitGoalResume(reviewed));
        var submit = client.SubmitGoalResumeAsync(reviewed, Token);
        await ReplyRead(peer, Resumed());
        var send = await peer.RequestAsync("prompt.submit");
        await peer.SendAsync(new { jsonrpc = "2.0", id = send.Id, error = new { code = 4001, message = "permission_denied" } });
        var refusal = await Assert.ThrowsAsync<GatewayRpcException>(() => submit);
        Assert.Equal("permission_denied", refusal.Message);
        Assert.False(client.CanSubmitGoalResume(reviewed));
        await Ping(peer, client);
    }

    [Fact]
    public async Task OnlyAnExplicitReviewSendsTheUneditedContinuationOnce()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var reviewed = await Review(peer, client);
        Assert.True(client.CanSubmitGoalResume(reviewed));
        Assert.False(client.CanSubmitGoalResume(reviewed with { }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitGoalResumeAsync(reviewed with { }, Token));
        await Ping(peer, client);
        var submit = client.SubmitGoalResumeAsync(reviewed, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitGoalResumeAsync(reviewed, Token));
        await ReplyRead(peer, Resumed());
        var request = await peer.RequestAsync("prompt.submit");
        Assert.Equal(5, request.Params.EnumerateObject().Count());
        Assert.Equal("chat", request.Params.GetProperty("session_id").GetString());
        Assert.Equal("desktop", request.Params.GetProperty("surface").GetString());
        Assert.Equal(ResumeToken, request.Params.GetProperty("goal_resume").GetString());
        Assert.Equal(Continuation, request.Params.GetProperty("text").GetString());
        string? id = request.Params.GetProperty("submission_id").GetString();
        Assert.True(Guid.TryParseExact(id, "N", out _));
        Assert.False(client.CanSubmitGoalResume(reviewed));
        await peer.ResultAsync(request, Admission("first"));
        Assert.Equal(new GatewayReceipt("chat", id!, "first", "queued", null, 1), await submit);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitGoalResumeAsync(reviewed, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("command")]
    [InlineData("title")]
    [InlineData("waiting")]
    [InlineData("display")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("round")]
    [InlineData("clock")]
    [InlineData("length")]
    [InlineData("digest")]
    public async Task AGeneratedPromptCannotBecomeOrdinaryInputIfAnOwnerReturnsAnInvalidResume(string problem)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        await peer.MountAsync(client);
        var reviewed = await Review(peer, client, reply =>
        {
            switch (problem)
            {
                case "title": reply["control"]!["goal"]!["title"] = "Another goal"; break;
                case "waiting": reply["control"] = JsonSerializer.SerializeToNode(Cards("waiting")); break;
                case "display": reply["dispatch"]!["display"] = "/goal clear"; break;
                case "missing": reply.AsObject().Remove("goal_resume"); break;
                case "malformed": reply["goal_resume"] = "not-a-token"; break;
                case "round": reply["goal_resume"] = ResumeToken.Replace("1700000000", "1699999990"); break;
                case "clock": reply["goal_resume"] = ResumeToken.Replace("1700000120", "1699999999"); break;
                case "length": reply["goal_resume"] = ResumeToken.Replace(":28:", ":29:"); break;
                case "digest": reply["dispatch"]!["message"] = Continuation.Replace("Check", "Write"); break;
            }
        }, problem == "command" ? GoalPause : GoalResume);
        Assert.False(client.CanSubmitGoalResume(reviewed));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitGoalResumeAsync(reviewed, Token));
        Assert.DoesNotContain(Continuation, failure.ToString());
        Assert.DoesNotContain(ResumeToken, failure.ToString());
        await Ping(peer, client);
    }
}
