using Hermes.Gateway.Tests;
using static Hermes.Cli.Tests.GatewayTerminalFixture;

namespace Hermes.Cli.Tests;

public sealed class GatewayQueueTests
{
    private static object Row(string id, string text, bool active = false, int images = 0, int generation = 1) => new
    {
        @ref = new { session_id = "chat", profile_id = "default" }, admission_id = id, input_id = "input-" + id, text,
        status = active ? "started" : "queued", execution_generation = active ? generation : (int?)null,
        attachment_count = images, steering = false,
        controls = active ? Array.Empty<string>() : images > 0 ? ["send_next"] : ["replace", "send_next", "steer"]
    };

    private static object Receipt(string id) => new
    {
        @ref = new { session_id = "chat", profile_id = "default" }, admission_id = id, status = "queued"
    };

    private static object Handle(int generation) => new
    {
        @ref = new { session_id = "chat", profile_id = "default" }, instance_id = "instance", execution_generation = generation
    };

    private static Task Complete(Peer peer, string id, int generation, int seq, string answer) => peer.EventAsync(new
    {
        type = "message.complete", session_id = "chat", replay_epoch = "epoch", execution_generation = generation, seq,
        admission_id = id, payload = new { text = answer, status = "complete" }
    });

    private static async Task Queue(Peer peer, object[] rows, string? active = null, int generation = 1, string source = "gui")
    {
        var request = await peer.RequestAsync("prompt.queue_snapshot");
        Assert.Equal("chat", request.Params.GetProperty("session_id").GetString());
        await peer.ResultAsync(request, new
        {
            session_id = "chat", profile_id = "default", source, execution_generation = generation,
            queue_held = active == null && rows.Length > 0, running = active != null, active_admission_id = active,
            pending = rows
        });
    }

    private static string[] Order(Request request) =>
        request.Params.GetProperty("expected_admission_ids").EnumerateArray().Select(v => v.GetString()!).ToArray();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdleQueueAliasIsNotQuitAndNeverDispatchesALiteralAsACommand(bool native)
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            if (native)
                for (int i = 0; i < 4; i++) await Queue(peer, []);
            var submit = await peer.RequestAsync("prompt.submit");
            Assert.Equal("/help", submit.Params.GetProperty("text").GetString());
            await peer.ResultAsync(submit, Receipt("first"));
            await Complete(peer, "first", 2, 1, "Literal reply");
        }, lines: "/q\n/stop\n/s never\n/q add /help\n/exit\n", queueUpdates: native);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("No queued messages", result.Error);
        Assert.Contains("No matching active", result.Error);
        Assert.Contains("Literal reply", result.Out);
        Assert.DoesNotContain("Type a message", result.Out);
    }

    [Theory]
    [InlineData("edit", "/q edit 2 revised")]
    [InlineData("move", "/q move 2 1")]
    [InlineData("remove", "/q rm 2")]
    [InlineData("clear", "/q clear\ny")]
    public async Task OrderedGatewayEditsCannotIncludeTheActiveTurnOrGrantResume(string action, string input)
    {
        using var f = new CliFixture();
        var result = await Run(f, ["chat", "--gateway", "-r", "chat"], async peer =>
        {
            object[] rows = [Row("one", "first"), Row("two", "second")];
            await Queue(peer, rows);
            await Queue(peer, rows);
            var change = await peer.RequestAsync("prompt.update_queue");
            Assert.True(change.Params.GetProperty("expected_queue_held").GetBoolean());
            Assert.Equal(["one", "two"], Order(change));
            Assert.Equal(action, change.Params.GetProperty("action").GetString());
            if (action != "clear") Assert.Equal("two", change.Params.GetProperty("admission_id").GetString());
            if (action == "move") Assert.Equal(0, change.Params.GetProperty("position").GetInt32());
            if (action == "edit") Assert.Equal("revised", change.Params.GetProperty("text").GetString());
            string[] after = action switch
            {
                "clear" => [], "move" => ["two", "one"], "remove" => ["one"], _ => ["one", "new"]
            };
            await peer.ResultAsync(change, new
            {
                session_id = "chat", action, request_id = change.Params.GetProperty("request_id").GetString(),
                execution_generation = 1, queue_held = after.Length > 0, admission_ids = after,
                removed = action == "clear" ? new[] { "one", "two" } : action == "move" ? [] : ["two"],
                receipt = action == "edit" ? Receipt("new") : null
            });
        }, lines: "/q\n" + input + "\n/quit\n", queueUpdates: true);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Gateway queue updated", result.Error);
        Assert.Contains("1. first", result.Error);
        Assert.Contains("2. second", result.Error);
        Assert.DoesNotContain("queue_drain", result.Error);
    }

    [Fact]
    public async Task StalePositionsAndCrossTurnControlsAreRefusedUntilTheLatestReview()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await Queue(peer, [Row("first", "same")]);
            await Queue(peer, [Row("replaced", "same")]);
            await Queue(peer, [Row("parent", "go", true)], "parent");
            await Queue(peer, [Row("next", "other", true, generation: 2)], "next", 2);
            await Queue(peer, [Row("next", "other", true, generation: 2)], "next", 2);
            var steer = await peer.RequestAsync("session.steer");
            Assert.Equal("specific", steer.Params.GetProperty("text").GetString());
            Assert.Equal("next", steer.Params.GetProperty("active_admission_id").GetString());
            Assert.Equal(2, steer.Params.GetProperty("execution_generation").GetInt32());
            await peer.ResultAsync(steer, new { text = "specific", status = "queued", execution_generation = 2 });
            await Queue(peer, [Row("next", "other", true, generation: 2)], "next", 2);
            var stop = await peer.RequestAsync("session.interrupt");
            Assert.Equal(2, stop.Params.GetProperty("execution_generation").GetInt32());
            Assert.Equal("next", stop.Params.GetProperty("active_admission_id").GetString());
            Assert.True(stop.Params.GetProperty("hold_queue").GetBoolean());
            await peer.ResultAsync(stop, Handle(2));
        }, lines: "/q\n/q rm 1\n/q\n/stop\n/s specific\n/stop\n/exit\n", queueUpdates: true);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(2, result.Error.Split("No change was sent").Length - 1);
        Assert.Contains("Steering note queued", result.Error);
        Assert.Contains("Requested a stop", result.Error);
    }

    [Fact]
    public async Task HeldAppendsUseTheReviewedOrderAndDrainFollowsReceiptsWithoutResending()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await Queue(peer, [Row("first", "existing")]);
            var add = await peer.RequestAsync("prompt.submit");
            Assert.Equal("later", add.Params.GetProperty("text").GetString());
            Assert.True(add.Params.GetProperty("queued").GetBoolean());
            Assert.True(add.Params.GetProperty("expected_queue_held").GetBoolean());
            Assert.Equal(["first"], Order(add));
            await peer.ResultAsync(add, Receipt("second"));
            object[] rows = [Row("first", "existing"), Row("second", "later")];
            await Queue(peer, rows);
            await Queue(peer, rows);
            var resume = await peer.RequestAsync("prompt.resume_queue");
            Assert.Equal(["first", "second"], Order(resume));
            await Complete(peer, "first", 2, 1, "First response");
            await Complete(peer, "second", 3, 2, "Second response");
            await peer.ResultAsync(resume, Handle(2));
            var next = await peer.RequestAsync("prompt.submit");
            Assert.Equal("Fresh", next.Params.GetProperty("text").GetString());
            await peer.ResultAsync(next, Receipt("third"));
            await Complete(peer, "third", 4, 3, "Third response");
        }, lines: "/queue later\n/q drain\nn\n/q drain\ny\nFresh\n/exit\n", queueUpdates: true);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Gateway message held", result.Error);
        Assert.Contains("No request to release", result.Error);
        Assert.Equal(2, result.Error.Split("Allow once?").Length - 1);
        Assert.Contains("First response", result.Out);
        Assert.Contains("Second response", result.Out);
        Assert.Contains("Third response", result.Out);
    }

    [Fact]
    public async Task NativeDrainCannotReleaseHiddenAttachmentsOrCredentialsOrEditReadOnlySources()
    {
        using var f = new CliFixture();
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            await Queue(peer, [Row("sample", "invisible", images: 1)]);
            await Queue(peer, [Row("sample", Credential)]);
            await Queue(peer, [Row("sample", "content")], source: "api");
            await Queue(peer, [Row("sample", "content")], source: "api");
        }, lines: "/q drain\n/q drain\n/q\n/q edit 1 rejected\n/exit\n", queueUpdates: true);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("queued attachments", result.Error);
        Assert.Contains("sensitive text", result.Error);
        Assert.Contains("does not support", result.Error);
        Assert.DoesNotContain("Allow once?", result.Error);
    }

    [Fact]
    public async Task LegacyOwnerNeedsExplicitFifoReplacementAndSupportsOnlyBoundControlRequests()
    {
        using var f = new CliFixture();
        object mount = new
        {
            session_id = "chat", subscription_id = "sub", replay_epoch = "epoch", last_sequence = 0,
            revision = 1, execution_generation = 1, running = true, queue_held = false,
            pending = new[] { Row("parent", "request", true), Row("later", "waiting") },
            info = new { profile_id = "default", source = "gui" }
        };
        var result = await Run(f, ["gateway", "chat", "-r", "chat"], async peer =>
        {
            var replace = await peer.RequestAsync("prompt.replace_queued");
            Assert.Equal("later", replace.Params.GetProperty("admission_id").GetString());
            Assert.Equal("updated", replace.Params.GetProperty("text").GetString());
            await peer.ResultAsync(replace, Receipt("replacement"));
            var steer = await peer.RequestAsync("session.steer");
            Assert.Equal(1, steer.Params.GetProperty("execution_generation").GetInt32());
            await peer.ResultAsync(steer, new { status = "rejected", text = "note", execution_generation = 1 });
            var stop = await peer.RequestAsync("session.interrupt");
            Assert.Equal(1, stop.Params.GetProperty("execution_generation").GetInt32());
            Assert.True(stop.Params.GetProperty("hold_queue").GetBoolean());
            await peer.ResultAsync(stop, Handle(1));
        }, lines: "/q\n/q rm 1\n/q edit 1 updated\ny\n/s note\n/stop\n/quit\n", snapshot: mount);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("lacks ordered queue updates", result.Error);
        Assert.Contains("does not support", result.Error);
        Assert.Contains("Replacement accepted", result.Error);
        Assert.Contains("did not accept", result.Error);
    }
}
