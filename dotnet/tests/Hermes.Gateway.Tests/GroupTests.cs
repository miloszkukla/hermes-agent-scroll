namespace Hermes.Gateway.Tests;

public sealed class GroupTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static object Room(string id = "room") => new
    {
        room_id = id, name = "Review", updated_at = 1_755_000_000.0,
        members = new[]
        {
            new { member_id = "alpha", profile = "alpha", handle = "alpha", display_name = "Alpha" },
            new { member_id = "beta", profile = "beta", handle = "beta", display_name = "Beta" }
        }
    };

    static object Entry(long sequence, string room = "room", string kind = "message.user") => new
    {
        room_id = room, seq = sequence, event_id = "server:" + sequence, kind,
        actor = new { kind = "member", id = "beta", display_name = "Beta" },
        payload = new { text = "Review this" }, created_at = 1_755_000_000.0
    };

    [Fact]
    public async Task DiscoveryAndCreationUseOnlyTheSelectedLocalRoster()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var read = client.GroupCapabilitiesAsync(Token);
        var capabilities = await peer.RequestAsync("groups.capabilities");
        await peer.ResultAsync(capabilities, new
        {
            driver = true, seatable_profiles = new[] { "alpha", "beta" }, methods = new[] { "groups.create", "groups.list" }
        });
        var result = await read;
        Assert.True(result.Driver);
        Assert.Equal(["alpha", "beta"], result.Profiles);
        Assert.Contains("groups.create", result.Methods);
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateGroupAsync("Review", ["alpha"], cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateGroupAsync("Review", ["alpha", "ALPHA"], cancellationToken: Token));
        var creating = client.CreateGroupAsync("Review", result.Profiles, "room", Token);
        var create = await peer.RequestAsync("groups.create");
        Assert.Equal("room", create.Params.GetProperty("room_id").GetString());
        var members = create.Params.GetProperty("members").EnumerateArray().ToArray();
        Assert.Equal(["alpha", "beta"], members.Select(m => m.GetProperty("member_id").GetString()));
        Assert.DoesNotContain(members, m => m.TryGetProperty("target", out _));
        await peer.ResultAsync(create, new { room = Room() });
        var group = await creating;
        Assert.Equal("room", group.Id);
        Assert.Equal(["Alpha", "Beta"], group.Members.Select(m => m.DisplayName));
        var listing = client.ListGroupsAsync(Token);
        var first = await peer.RequestAsync("groups.list");
        await peer.ResultAsync(first, new { rooms = new[] { Room() }, next_offset = 100 });
        var second = await peer.RequestAsync("groups.list");
        Assert.Equal(100, second.Params.GetProperty("offset").GetInt64());
        await peer.ResultAsync(second, new { rooms = new[] { Room("other") } });
        Assert.Equal(["room", "other"], (await listing).Select(room => room.Id));
    }

    [Fact]
    public async Task LogPaginatesThroughActivityEventsWithoutDroppingTheCursor()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var read = client.GetGroupAsync("room", 4, Token);
        var state = await peer.RequestAsync("groups.state");
        await peer.ResultAsync(state, new { room = Room(), driver_status = new { working = true, blocked = false } });
        var first = await peer.RequestAsync("groups.log");
        Assert.Equal(4, first.Params.GetProperty("since_seq").GetInt64());
        await peer.ResultAsync(first, new { events = new[] { Entry(5), Entry(6, kind: "turn.started") }, has_more = true, cursor = 6, latest_seq = 7 });
        var second = await peer.RequestAsync("groups.log");
        Assert.Equal(6, second.Params.GetProperty("since_seq").GetInt64());
        await peer.ResultAsync(second, new { events = new[] { Entry(7, kind: "message.member") }, has_more = false, cursor = 7, latest_seq = 7 });
        var result = await read;
        Assert.Equal(7, result.LastSequence);
        Assert.Equal("Beta", result.Events[^1].Actor);
        Assert.True(result.Working);
        Assert.False(result.Blocked);
        Assert.Equal(["message.user", "turn.started", "message.member"], result.Events.Select(e => e.Kind));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumingAGroupRequiresAScopedHoldAndAnExactReceipt(bool foreign)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        string hold = Guid.NewGuid().ToString("N");
        var read = client.GetGroupAsync("room", 4, Token);
        await peer.ResultAsync(await peer.RequestAsync("groups.state"), new
        {
            room = Room(), driver_status = new
            {
                blocked = true, hold_id = hold, counts = new { queued = 2 }, can_resume = true, queued_input_seqs = new[] { 5, 7 }
            }
        });
        await peer.ResultAsync(await peer.RequestAsync("groups.log"), new
        {
            events = new[] { Entry(5), Entry(6, kind: "turn.started"), Entry(7) }, cursor = 7, latest_seq = 7
        });
        var result = await read;
        Assert.True(result.CanResume);
        Assert.Equal(hold, result.HoldId);
        Assert.Equal([5L, 7L], result.QueuedInputSequences);
        await Assert.ThrowsAsync<ArgumentException>(() => client.ResumeGroupAsync("room", "other", Token));
        var resume = client.ResumeGroupAsync("room", hold, Token);
        var request = await peer.RequestAsync("groups.resume");
        Assert.Equal("room", request.Params.GetProperty("room_id").GetString());
        Assert.Equal(hold, request.Params.GetProperty("hold_id").GetString());
        await peer.ResultAsync(request, new { room_id = foreign ? "other" : "room", resumed = 2 });
        if (foreign) await Assert.ThrowsAsync<InvalidDataException>(() => resume);
        else Assert.Equal(2, await resume);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 1)]
    [InlineData(1, 1)]
    [InlineData(1, 3)]
    public async Task GroupDoesNotOfferAnUnverifiableOrder(int first, int second)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var read = client.GetGroupAsync("room", 0, Token);
        await peer.ResultAsync(await peer.RequestAsync("groups.state"), new
        {
            room = Room(), driver_status = new
            {
                blocked = true, hold_id = Guid.NewGuid().ToString("N"), counts = new { queued = 2 },
                can_resume = true, queued_input_seqs = new[] { first, second }
            }
        });
        await peer.ResultAsync(await peer.RequestAsync("groups.log"), new { events = new[] { Entry(1), Entry(2) }, cursor = 2, latest_seq = 2 });
        await Assert.ThrowsAsync<InvalidDataException>(() => read);
    }

    [Theory]
    [InlineData(2, "room")]
    [InlineData(1, "other")]
    public async Task RejectsLogGapsAndWrongRoomIds(int sequence, string room)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var read = client.GetGroupAsync("room", cancellationToken: Token);
        var state = await peer.RequestAsync("groups.state");
        await peer.ResultAsync(state, new { room = Room() });
        var first = await peer.RequestAsync("groups.log");
        await peer.ResultAsync(first, new { events = new[] { Entry(sequence, room) }, cursor = sequence, latest_seq = sequence });
        await Assert.ThrowsAsync<InvalidDataException>(() => read);
    }

    [Fact]
    public async Task SendChecksClientIdentityAndDestructiveOperationsCheckTheirReceipts()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var sending = client.SendGroupAsync("room", "Review this", "stable", Token);
        var submit = await peer.RequestAsync("groups.send");
        Assert.Equal("stable", submit.Params.GetProperty("event_id").GetString());
        Assert.Equal("stable", submit.Params.GetProperty("payload").GetProperty("thread_id").GetString());
        await peer.ResultAsync(submit, new { client_event_id = "other", accepted = true, @event = Entry(1) });
        await Assert.ThrowsAsync<InvalidDataException>(() => sending);
        var retry = client.SendGroupAsync("room", "Review this", "stable", Token);
        var next = await peer.RequestAsync("groups.send");
        Assert.Equal(submit.Params.GetRawText(), next.Params.GetRawText());
        await peer.ResultAsync(next, new { client_event_id = "stable", accepted = true, @event = Entry(1) });
        Assert.Equal("server:1", (await retry).Id);
        var stopping = client.StopGroupAsync("room", Token);
        var stop = await peer.RequestAsync("groups.stop");
        Assert.Equal("room", stop.Params.GetProperty("room_id").GetString());
        await peer.ResultAsync(stop, new { cancelled = 2 });
        Assert.Equal(2, await stopping);
        var disbanding = client.DisbandGroupAsync("room", Token);
        var disband = await peer.RequestAsync("groups.disband");
        await peer.ResultAsync(disband, new { tombstone = new { room_id = "other", disbanded_at = 1_755_000_001.0 } });
        await Assert.ThrowsAsync<InvalidDataException>(() => disbanding);
    }
}
