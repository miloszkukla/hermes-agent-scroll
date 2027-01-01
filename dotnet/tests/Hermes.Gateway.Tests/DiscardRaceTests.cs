using System.Text.Json.Nodes;

namespace Hermes.Gateway.Tests;

public sealed partial class DiscardTests
{
    [Theory]
    [InlineData("removed-sibling")]
    [InlineData("changed-sibling")]
    [InlineData("extra-sibling")]
    [InlineData("added-waiter")]
    [InlineData("held")]
    [InlineData("swapped-order")]
    [InlineData("message")]
    [InlineData("generation")]
    [InlineData("revision")]
    [InlineData("sequence")]
    [InlineData("controls")]
    public async Task RechecksTheWholeEvidenceImmediatelyBeforeWriting(string change)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, false);
        var review = (await Read(peer, client, false)).Review("selected");
        var data = Response(false);
        var rows = data["pending"]!.AsArray();
        switch (change)
        {
            case "removed-sibling": rows.RemoveAt(0); break;
            case "changed-sibling": rows[0]!["execution_generation"] = 5; break;
            case "extra-sibling": rows.Insert(2, Row("new-sibling", 10, 6, false)); break;
            case "added-waiter": rows.Add(Row("new-waiter", 15, null, false)); break;
            case "held": data["queue_held"] = false; break;
            case "swapped-order": rows.RemoveAt(0); rows.Insert(1, Row("first", 11, 6, false)); break;
            case "message": rows[3]!["text"] = "different private waiting text"; break;
            case "generation": data["execution_generation"] = 9; break;
            case "revision": data["revision"] = 5; break;
            case "sequence": data["last_sequence"] = 1; break;
            case "controls": rows[3]!["controls"] = new JsonArray(); break;
        }
        var resolve = client.ResolveUnknownAsync(review, Token);
        await Poll(peer, false, data);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolve);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(review, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("subscription_id")]
    [InlineData("authority_epoch")]
    [InlineData("instance_id")]
    [InlineData("profile_id")]
    [InlineData("session_id")]
    [InlineData("stored_session_id")]
    [InlineData("pending_complete")]
    [InlineData("active_admission_id")]
    [InlineData("source")]
    public async Task RefusesIncompleteOrMisdirectedNativeSnapshots(string field)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, true);
        var review = (await Read(peer, client, true)).Review("selected");
        var resolve = client.ResolveUnknownAsync(review, Token);
        var data = Response(true);
        if (field == "pending_complete") data.Remove(field);
        else if (field == "authority_epoch") data[field] = 6;
        else data[field] = "changed";
        await Poll(peer, true, data);
        await Assert.ThrowsAsync<InvalidDataException>(() => resolve);
        await Ping(peer, client);
    }

    [Fact]
    public async Task RequiresExactCurrentClientMountAndNewReviewAfterAnyFreshRead()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        await using var second = new GatewayClient();
        var peer = await Connect(server, client, true);
        var other = await Connect(server, second, true);
        var wrongClient = (await Read(peer, client, true)).Review("selected");
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.ResolveUnknownAsync(wrongClient, Token));
        await Ping(other, second);
        var stale = (await Read(peer, client, true)).Review("selected");
        var fresh = (await Read(peer, client, true)).Review("selected");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(stale, Token));
        await Mount(peer, client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(fresh, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadDiscardAsync("missing", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await client.RequestAsync("prompt.resolve_unknown", new { session_id = "chat" }, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task OlderNativeOwnerDoesNotFallBackToAWeakerWireWrite()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, true, legacyNative: true);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ReadDiscardAsync("chat", Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task AnEventOnTheWireInvalidatesTheReviewBeforeProjectionCatchesUp()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, false);
        var review = (await Read(peer, client, false)).Review("selected");
        var resolve = client.ResolveUnknownAsync(review, Token);
        var poll = await peer.RequestAsync("session.resume");
        await peer.EventAsync(new
        {
            session_id = "chat", type = "session.info", replay_epoch = "replay", seq = 1, execution_generation = 8,
            payload = new { running = false, queue_held = false, pending = Array.Empty<object>() }
        });
        await peer.ResultAsync(poll, Response(false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolve);
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during-read")]
    [InlineData("after-write")]
    public async Task CancellationIsUncertainOnlyAfterWriteAndCannotReplay(string timing)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, false);
        var review = (await Read(peer, client, false)).Review("selected");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (timing == "before") await cancel.CancelAsync();
        var resolve = client.ResolveUnknownAsync(review, cancel.Token);
        if (timing == "during-read")
        {
            var poll = await peer.RequestAsync("session.resume");
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolve);
            await peer.ResultAsync(poll, Response(false));
        }
        else if (timing == "after-write")
        {
            await Poll(peer, false);
            var write = await peer.RequestAsync("prompt.resolve_unknown");
            await cancel.CancelAsync();
            var loss = await Assert.ThrowsAsync<GatewayDiscardUncertainException>(() => resolve);
            Assert.Equal("selected", loss.AdmissionId);
            Assert.Equal("chat", loss.SessionId);
            await peer.ResultAsync(write, Receipt());
            var fresh = client.ReadDiscardAsync("chat", Token);
            var cleared = Response(false);
            cleared["pending"] = new JsonArray();
            await Poll(peer, false, cleared);
            Assert.Empty((await fresh).Unknown);
            Assert.Empty((await client.ReadQueueAsync("chat", Token)).Pending);
        }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolve);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(review, Token));
        await Ping(peer, client);
    }

    [Fact]
    public async Task SocketLossPreservesUncertaintyAndRequiresAReconciledNewChoice()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, true);
        var review = (await Read(peer, client, true)).Review("selected");
        var first = client.ResolveUnknownAsync(review, Token);
        await Poll(peer, true);
        _ = await peer.RequestAsync("prompt.resolve_unknown");
        peer.Abort();
        await Assert.ThrowsAsync<GatewayDiscardUncertainException>(() => first);
        var reconnect = client.ReconnectAsync("fresh", Token);
        var next = await server.HandshakeAsync("fresh", queueUpdates: true, discard: true);
        var replay = await next.RequestAsync("session.events.since");
        await next.ResultAsync(replay, new { replay_epoch = "replay", truncated = true, snapshot_required = true });
        await next.ResultAsync(await next.RequestAsync("session.resume"), Response(false));
        await reconnect;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(review, Token));
        await Ping(next, client);
        var fresh = (await Read(next, client, true)).Review("selected");
        var action = client.ResolveUnknownAsync(fresh, Token);
        await Poll(next, true);
        await next.ResultAsync(await next.RequestAsync("prompt.resolve_unknown"), Receipt());
        Assert.Equal("interrupted", (await action).Outcome);
        await Ping(next, client);
    }

    [Theory]
    [InlineData("admission_id")]
    [InlineData("epoch")]
    [InlineData("generation")]
    [InlineData("sequence")]
    [InlineData("profile")]
    [InlineData("session")]
    [InlineData("input_id")]
    [InlineData("active")]
    [InlineData("outcome")]
    [InlineData("malformed")]
    [InlineData("contradictory")]
    [InlineData("outcome_unknown")]
    [InlineData("stale_generation")]
    [InlineData("unknown_execution")]
    public async Task IdentityAndTerminalOutcomeMustBeConfirmed(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, true);
        var review = (await Read(peer, client, true)).Review("selected");
        var resolve = client.ResolveUnknownAsync(review, Token);
        await Poll(peer, true);
        var write = await peer.RequestAsync("prompt.resolve_unknown");
        var data = Receipt();
        switch (fault)
        {
            case "admission_id": data["admission_id"] = "first"; break;
            case "epoch": data["authority_epoch"] = 5; break;
            case "generation": data["execution_generation"] = 8; break;
            case "sequence": data["sequence"] = 11; break;
            case "profile": data["ref"]!["profile_id"] = "foreign"; break;
            case "session": data["ref"]!["session_id"] = "other"; break;
            case "input_id": data["input_id"] = "input-first"; break;
            case "active": data["status"] = "started"; break;
            case "outcome": data["outcome"] = "untrusted_private_error"; break;
            case "malformed": data.Remove("status"); break;
        }
        var error = new { code = -32000, message = fault == "contradictory" ? "unknown_execution" : fault };
        if (fault == "contradictory") await peer.SendAsync(new { jsonrpc = "2.0", id = write.Id, result = data, error });
        else if (fault is "stale_generation" or "unknown_execution" or "outcome_unknown")
            await peer.SendAsync(new { jsonrpc = "2.0", id = write.Id, error });
        else await peer.ResultAsync(write, data);
        if (fault is "stale_generation" or "unknown_execution")
            Assert.Equal(fault, (await Assert.ThrowsAsync<GatewayRpcException>(() => resolve)).Message);
        else
        {
            var problem = await Assert.ThrowsAsync<GatewayDiscardUncertainException>(() => resolve);
            Assert.DoesNotContain("private", problem.ToString());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(review, Token));
        await Ping(peer, client);
    }
}
