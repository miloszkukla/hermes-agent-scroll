using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hermes.Gateway.Tests;

public sealed partial class DiscardTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static JsonObject Row(string id, int seq, int? generation, bool native)
    {
        var unknown = generation != null;
        return JsonSerializer.SerializeToNode(new
        {
            @ref = new { session_id = "chat", profile_id = "default" }, admission_id = id, input_id = $"input-{id}",
            sequence = seq, authority_epoch = unknown ? 2 : 5, execution_generation = generation,
            status = unknown ? "unknown" : "queued", outcome = (string?)null,
            text = native && unknown ? "" : $"private text {seq}", steering = false,
            controls = unknown ? Array.Empty<string>() : ["replace"], attachment_count = 0
        })!.AsObject();
    }

    static JsonObject Response(bool native)
    {
        var result = JsonSerializer.SerializeToNode(new
        {
            session_id = "chat", stored_session_id = "chat", subscription_id = "mount", authority_epoch = 5,
            running = false, queue_held = true, execution_generation = 8,
            pending = new[] { Row("first", 11, 6, native), Row("selected", 12, 6, native),
                Row("other-group", 13, 7, native), Row("waiting", 14, null, native) }
        })!.AsObject();
        if (native)
        {
            result["profile_id"] = "default";
            result["source"] = "gui";
            result["instance_id"] = "instance";
            result["pending_complete"] = true;
            result["active_admission_id"] = null;
        }
        else
        {
            result["last_sequence"] = 0;
            result["revision"] = 4;
            result["replay_epoch"] = "replay";
            result["info"] = new JsonObject { ["profile_id"] = "default", ["source"] = "gui" };
        }
        return result;
    }

    static JsonObject Receipt(string outcome = "interrupted") => new()
    {
        ["ref"] = new JsonObject { ["profile_id"] = "default", ["session_id"] = "chat" },
        ["admission_id"] = "selected", ["authority_epoch"] = 2, ["execution_generation"] = 6,
        ["sequence"] = 12, ["status"] = "terminal", ["outcome"] = outcome
    };

    static async Task Mount(Peer peer, GatewayClient client)
    {
        var open = client.ResumeAsync("chat", Token);
        var data = Response(false);
        data["pending"] = new JsonArray();
        data["queue_held"] = false;
        await peer.ResultAsync(await peer.RequestAsync("session.resume"), data);
        Assert.Empty((await open).Pending);
    }

    static async Task<Peer> Connect(TestGateway server, GatewayClient client, bool native, bool legacyNative = false)
    {
        var open = client.ConnectAsync(server.Endpoint, "discard", Token);
        var peer = await server.HandshakeAsync("discard", queueUpdates: native, discard: native && !legacyNative);
        await open;
        await Mount(peer, client);
        return peer;
    }

    static async Task Poll(Peer peer, bool native, object? data = null)
    {
        var read = await peer.RequestAsync(native ? "prompt.queue_snapshot" : "session.resume");
        Assert.Equal("chat", read.Params.String("session_id"));
        Assert.Equal(!native, read.Params.Flag("omit_messages"));
        Assert.Equal(native ? 1 : 2, read.Params.EnumerateObject().Count());
        await peer.ResultAsync(read, data ?? Response(native));
    }

    static async Task<GatewayDiscardSnapshot> Read(Peer peer, GatewayClient client, bool native)
    {
        var read = client.ReadDiscardAsync("chat", Token);
        await Poll(peer, native);
        return await read;
    }

    static async Task Ping(Peer peer, GatewayClient client)
    {
        var check = client.RequestAsync("ping", cancellationToken: Token);
        await peer.ResultAsync(await peer.RequestAsync("ping"), new { ok = true });
        Assert.True((await check).Flag("ok"));
    }

    [Theory]
    [InlineData(false, "completed")]
    [InlineData(false, "interrupted")]
    [InlineData(true, "interrupted")]
    [InlineData(true, "failed")]
    public async Task ReviewsWholeAffectedGroupAndPollsAgainBeforeOneConditionalRequest(bool native, string outcome)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native);
        var snapshot = await Read(peer, client, native);
        Assert.Equal(5, snapshot.OwnerEpoch);
        Assert.Equal(8, snapshot.ExecutionGeneration);
        Assert.True(snapshot.QueueHeld);
        Assert.Equal(["first", "selected", "other-group"], snapshot.Unknown.Select(p => p.AdmissionId));
        Assert.Throws<ArgumentException>(() => snapshot.Review("sel"));
        Assert.Throws<ArgumentException>(() => snapshot.Review("Selected"));
        Assert.Throws<ArgumentException>(() => snapshot.Review("waiting"));
        Assert.Throws<ArgumentException>(() => snapshot.Review("input-selected"));
        var review = snapshot.Review("selected");
        Assert.Throws<InvalidOperationException>(() => snapshot.Review("first"));
        Assert.Equal(["first", "selected"], review.Group.Select(p => p.AdmissionId));
        Assert.Throws<NotSupportedException>(() => ((IList<GatewayPending>)review.Group).Clear());
        Assert.Equal("waiting", Assert.Single(review.Waiting).AdmissionId);
        Assert.Equal(6, review.ExecutionGeneration);
        Assert.Contains("first", review.Details);
        Assert.Contains("selected", review.Details);
        Assert.Contains("waiting", review.Details);
        Assert.Contains("captured result", review.Details);
        Assert.Contains("start immediately", review.Details);
        Assert.DoesNotContain("private text", review.Details);
        Assert.DoesNotContain("input-", review.Details);
        Assert.DoesNotContain("other-group", review.Details);
        var queueRead = client.ReadQueueAsync("chat", Token);
        if (native) await Poll(peer, true);
        var queue = await queueRead;
        Assert.False(queue.CanEdit || queue.CanEnqueue || queue.CanRemove || queue.CanControlTurn);
        Assert.Empty(Assert.Single(queue.Queued).Controls);
        Assert.Equal(4, queue.Pending.Count);
        var resolve = client.ResolveUnknownAsync(review, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(review, Token));
        await Poll(peer, native);
        var write = await peer.RequestAsync("prompt.resolve_unknown");
        Assert.Equal("chat", write.Params.String("session_id"));
        Assert.Equal("selected", write.Params.String("admission_id"));
        Assert.Equal(6, write.Params.Number("execution_generation"));
        Assert.Equal(native ? 9 : 3, write.Params.EnumerateObject().Count());
        if (native)
        {
            Assert.Equal(["first", "selected"], write.Params.Strings("expected_unknown_admission_ids"));
            Assert.Equal(["waiting"], write.Params.Strings("expected_admission_ids"));
            Assert.True(write.Params.Flag("expected_queue_held"));
            Assert.Equal(8, write.Params.Number("expected_session_generation"));
            Assert.Equal(5, write.Params.Number("expected_authority_epoch"));
            Assert.Equal("mount", write.Params.String("subscription_id"));
        }
        Assert.DoesNotContain("private text", write.Params.ToString());
        await peer.EventAsync(new
        {
            session_id = "chat", type = "session.info", replay_epoch = "replay", seq = 1, execution_generation = 9,
            payload = new { running = true, queue_held = false, pending = Array.Empty<object>() }
        });
        await peer.ResultAsync(write, Receipt(outcome));
        var receipt = await resolve;
        Assert.Equal("terminal", receipt.Status);
        Assert.Equal(outcome, receipt.Outcome);
        Assert.Equal("input-selected", receipt.SubmissionId);
        Assert.Equal("selected", receipt.AdmissionId);
        Assert.Equal(6, receipt.ExecutionGeneration);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveUnknownAsync(review, Token));
        await Ping(peer, client);
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("automation")]
    [InlineData("display")]
    [InlineData("hold")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-input")]
    [InlineData("duplicate-sequence")]
    [InlineData("partial")]
    [InlineData("truncated")]
    [InlineData("missing-generation")]
    [InlineData("future-generation")]
    [InlineData("epoch-conflict")]
    [InlineData("foreign-profile")]
    [InlineData("foreign-session")]
    [InlineData("active")]
    [InlineData("steering")]
    [InlineData("action")]
    [InlineData("started")]
    [InlineData("queued-generation")]
    [InlineData("outcome")]
    [InlineData("missing-row")]
    [InlineData("nested")]
    [InlineData("injected-id")]
    [InlineData("missing-controls")]
    [InlineData("control-slot")]
    [InlineData("oversized")]
    public async Task CannotSelectAPartialHiddenAmbiguousOrLiveSet(string fault)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, false);
        var data = Response(false);
        var rows = data["pending"]!.AsArray();
        var row = rows[0]!.AsObject();
        switch (fault)
        {
            case "hidden": row["display_kind"] = "hidden"; break;
            case "automation": row["automation"] = true; break;
            case "display": row["display_metadata"] = new JsonObject { ["model_only"] = true }; break;
            case "hold": row["detached_hold"] = new JsonObject(); break;
            case "duplicate-id": row["admission_id"] = "selected"; break;
            case "duplicate-input": row["input_id"] = "input-selected"; break;
            case "duplicate-sequence": row["sequence"] = 12; break;
            case "partial": data["pending_complete"] = false; break;
            case "truncated": data["pending_truncated"] = true; break;
            case "missing-generation": row["execution_generation"] = null; break;
            case "future-generation": row["execution_generation"] = 9; break;
            case "epoch-conflict": row["authority_epoch"] = 3; break;
            case "foreign-profile": row["ref"]!["profile_id"] = "other"; break;
            case "foreign-session": row["ref"]!["session_id"] = "other"; break;
            case "active": data["running"] = true; break;
            case "steering": row["steering"] = true; break;
            case "action": row["controls"] = new JsonArray("replace"); break;
            case "started": row["status"] = "started"; break;
            case "queued-generation": rows[3]!["execution_generation"] = 6; break;
            case "outcome": row["outcome"] = "completed"; break;
            case "missing-row": data["pending_count"] = 5; break;
            case "nested": rows[0] = new JsonArray(); break;
            case "injected-id": row["admission_id"] = "other\nID"; break;
            case "missing-controls": row.Remove("controls"); break;
            case "control-slot": data["open_requests"] = new JsonArray("pending"); break;
            case "oversized": for (int i = 0; i < 128; i++) rows.Add(Row("extra" + i, 100 + i, 5, false)); break;
        }
        var read = client.ReadDiscardAsync("chat", Token);
        await Poll(peer, false, data);
        if (fault == "active") await Assert.ThrowsAsync<InvalidOperationException>(() => read);
        else await Assert.ThrowsAsync<InvalidDataException>(() => read);
        await Ping(peer, client);
    }
}
