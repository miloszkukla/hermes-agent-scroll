using System.Text.Json;

namespace Hermes.Gateway.Tests;

public sealed class SessionSelectionTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task<Peer> Connect(TestGateway server, GatewayClient client, bool native = false, bool paging = false)
    {
        var connecting = client.ConnectAsync(server.Endpoint, "selection", Token);
        var peer = await server.HandshakeAsync("selection", selection: native, transcriptPaging: paging);
        await connecting;
        return peer;
    }

    static object Row(string id, string title, int time = 0, bool pinned = false) => new
    {
        session_id = id, title, source = "cli", message_count = 1, last_active_at = time, pinned, selection_token = "pick-" + id
    };

    static object Snapshot(string id, string title, bool? created = null, int revision = 0,
        string source = "cli", string profile = "default", bool omitted = false) => new
    {
        session_id = id, stored_session_id = id, info = new { title, source, profile_id = profile },
        subscription_id = "open", replay_epoch = "epoch", last_sequence = 0, messages_omitted = omitted,
        execution_generation = 0, revision, running = false, message_count = 0, messages = Array.Empty<object>(),
        pending = Array.Empty<object>(), named_created = created
    };

    [Fact]
    public async Task OriginalLiveAndStoredFeedsAreMergedInBoundedPagesWithoutRepeatingRows()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var first = client.BrowseAsync("  test ", 2, cancellationToken: Token);
        var live = await peer.RequestAsync("session.list");
        Assert.Equal("live", live.Params.GetProperty("scope").GetString());
        Assert.False(live.Params.TryGetProperty("query", out _));
        await peer.ResultAsync(live, new { sessions = new[] { Row("a", "Test A", 5), Row("b", "Unrelated"), Row("c", "Test C", 2) } });
        var stored = await peer.RequestAsync("session.list");
        Assert.Equal(2, stored.Params.GetProperty("limit").GetInt32());
        Assert.Equal("test", stored.Params.GetProperty("query").GetString());
        await peer.ResultAsync(stored, new { sessions = new[] { Row("a", "Test A"), Row("d", "Test D", pinned: true) }, next_cursor = "two" });
        var page = await first;
        Assert.Equal(["d", "a"], page.Sessions.Select(s => s.Id));
        Assert.True(page.More);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BrowseAsync("changed", 2, page.NextCursor, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BrowseAsync("test", 3, page.NextCursor, Token));
        var second = client.BrowseAsync("test", 2, page.NextCursor, Token);
        var next = await peer.RequestAsync("session.list");
        Assert.Equal("two", next.Params.GetProperty("cursor").GetString());
        await peer.ResultAsync(next, new { sessions = new[] { Row("e", "Test E", 1) } });
        page = await second;
        Assert.Equal(["c", "e"], page.Sessions.Select(s => s.Id));
        Assert.False(page.More);
        var open = client.OpenSessionAsync(page.Sessions[0], Token);
        var selected = await peer.RequestAsync("session.resume");
        Assert.Equal("c", selected.Params.GetProperty("session_id").GetString());
        Assert.False(selected.Params.TryGetProperty("title", out _));
        Assert.False(selected.Params.TryGetProperty("selection_token", out _));
        await peer.ResultAsync(selected, Snapshot("c", "Test C"));
        Assert.Equal("c", (await open).Id);
    }

    [Fact]
    public async Task SelectionAndCursorsAreOpaqueAndBoundToTheOriginalClient()
    {
        await using var server = await TestGateway.StartAsync();
        await using var first = new GatewayClient();
        await using var second = new GatewayClient();
        var peer = await Connect(server, first, native: true);
        await Connect(server, second, native: true);
        var browse = first.BrowseAsync(limit: 1, cancellationToken: Token);
        var request = await peer.RequestAsync("session.list");
        Assert.Equal("stored", request.Params.GetProperty("scope").GetString());
        await peer.ResultAsync(request, new { sessions = new[] { Row("chat", "original") }, next_cursor = "more" });
        var page = await browse;
        var row = Assert.Single(page.Sessions);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.OpenSessionAsync(row, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.OpenSessionAsync(row with { }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.BrowseAsync(null, 1, page.NextCursor, Token));
        var open = first.OpenSessionAsync(row, Token);
        var resume = await peer.RequestAsync("session.resume");
        Assert.Equal("pick-chat", resume.Params.GetProperty("selection_token").GetString());
        await peer.ResultAsync(resume, Snapshot(row.Id, "original"));
        Assert.Equal("original", (await open).Title);
    }

    [Theory]
    [InlineData("changed-id", "original", "default")]
    [InlineData("chat", "changed-title", "default")]
    [InlineData("chat", "original", "changed-profile")]
    public async Task MisdirectedOrStaleSelectionIsNeverPublished(string id, string title, string profile)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        var resolving = client.ResolveSessionAsync("original", Token);
        var lookup = await peer.RequestAsync("session.list");
        Assert.Equal("original", lookup.Params.GetProperty("title").GetString());
        Assert.False(lookup.Params.TryGetProperty("scope", out _));
        await peer.ResultAsync(lookup, new { scope = "stored", sessions = new[] { Row("chat", "original") } });
        var row = await resolving;
        Assert.NotNull(row);
        bool applied = false;
        var open = client.OpenSessionAsync(row, Token, _ => applied = true);
        await peer.ResultAsync(await peer.RequestAsync("session.resume"), Snapshot(id, title, profile: profile));
        if (profile == "default") await Assert.ThrowsAsync<InvalidOperationException>(() => open);
        else await Assert.ThrowsAsync<InvalidDataException>(() => open);
        Assert.False(applied);
        Assert.Throws<InvalidOperationException>(() => client.PrepareRename(id));
    }

    [Theory]
    [InlineData("too-many")]
    [InlineData("no-token")]
    [InlineData("profile")]
    [InlineData("scope")]
    [InlineData("repeated-cursor")]
    public async Task MalformedOrUnboundedNativePagesFailClosed(string issue)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        var load = client.BrowseAsync(limit: 1, cancellationToken: Token);
        object[] rows = issue switch
        {
            "too-many" => [Row("one", "first"), Row("two", "second")],
            "no-token" => [new { session_id = "chat", message_count = 1 }],
            "profile" => [new { session_id = "chat", profile_id = "other", message_count = 1, selection_token = "id" }],
            _ => [Row("one", "first")]
        };
        var body = new { sessions = rows, scope = issue == "scope" ? "live" : "stored", next_cursor = "again" };
        await peer.ResultAsync(await peer.RequestAsync("session.list"), body);
        if (issue == "repeated-cursor")
        {
            load = client.BrowseAsync(null, 1, (await load).NextCursor, Token);
            await peer.ResultAsync(await peer.RequestAsync("session.list"), body);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => load);
    }

    [Fact]
    public async Task OriginalNamedCreationCannotPromiseAnEmptySessionAndLatestUsesTheExactSurface()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        Assert.False(client.SupportsExclusiveCreate);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.CreateNamedAsync("same", Token));
        var create = client.OpenNamedAsync("  same ", true, Token, source: "cli");
        var request = await peer.RequestAsync("session.create");
        Assert.Equal("same", request.Params.GetProperty("title").GetString());
        Assert.Equal("cli", request.Params.GetProperty("source").GetString());
        Assert.False(request.Params.TryGetProperty("create_only", out _));
        await peer.ResultAsync(request, Snapshot("original", "same #3", created: true));
        Assert.Null((await create).NamedCreated);
        var existing = client.OpenNamedAsync("same", false, Token);
        var open = await peer.RequestAsync("session.resume");
        Assert.Equal("same", open.Params.GetProperty("title").GetString());
        Assert.False(open.Params.TryGetProperty("session_id", out _));
        await peer.ResultAsync(open, Snapshot("original", "same #3"));
        Assert.False((await existing).NamedCreated);
        var latest = client.ResumeLatestAsync("cli", "/remote/work", Token);
        var choose = await peer.RequestAsync("session.resume");
        Assert.Equal("cli", choose.Params.GetProperty("latest").GetString());
        Assert.Equal("/remote/work", choose.Params.GetProperty("workspace").GetString());
        await peer.ResultAsync(choose, Snapshot("wrong", "same", source: "tui"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => latest);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ExclusiveCreateRequiresPositiveConfirmationAndEmptyState(bool? created, int revision)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        Assert.True(client.SupportsExclusiveCreate);
        bool applied = false;
        var create = client.CreateNamedAsync("new", Token, _ => applied = true);
        var request = await peer.RequestAsync("session.create");
        Assert.True(request.Params.GetProperty("create_only").GetBoolean());
        await peer.ResultAsync(request, Snapshot("original", "new", created, revision));
        await Assert.ThrowsAsync<InvalidDataException>(() => create);
        Assert.False(applied);
    }

    [Fact]
    public async Task ASecondMountOrAcceptedEditInvalidatesEarlierReviewHandles()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await peer.MountAsync(client);
        var rename = client.PrepareRename("chat");
        var branch = client.PrepareBranch("chat", 7);
        Assert.Equal(5, branch.Revision);
        Assert.Equal(1, branch.ExecutionGeneration);
        await peer.MountAsync(client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenameAsync(rename, "new", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BranchAsync(branch, "copy", Token));
        var next = client.PrepareRename("chat");
        var reviewed = client.PrepareBranch("chat", 8);
        var change = client.BranchAsync(reviewed, "  copy  here ", Token);
        var wire = await peer.RequestAsync("session.mutate");
        Assert.Equal("copy here", wire.Params.GetProperty("payload").GetProperty("title").GetString());
        Assert.Equal(8, wire.Params.GetProperty("payload").GetProperty("through_message_id").GetInt64());
        Assert.Throws<InvalidOperationException>(() => client.PrepareRename("chat"));
        await peer.ResultAsync(wire, new { operation = "branch", session_id = "chat", branched_session_id = "child", revision = 6 });
        Assert.Equal("child", await change);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenameAsync(next, "changed", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BranchAsync(reviewed, "copy here", Token));
    }

    [Fact]
    public async Task PrivateReviewCannotCrossAnUnresolvedNameMountOrItsReplacement()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, native: true);
        await peer.MountAsync(client);
        var rename = client.PrepareRename("chat");
        var open = client.OpenNamedAsync("A conversation", false, Token);
        var pending = await peer.RequestAsync("session.resume");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenameAsync(rename, "wrong", Token));
        Assert.Throws<InvalidOperationException>(() => client.PrepareBranch("chat"));
        await peer.ResultAsync(pending, Snapshot("chat", "A conversation"));
        await open;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenameAsync(rename, "wrong", Token));
        var accepted = client.RenameAsync(client.PrepareRename("chat"), "fresh", Token);
        var request = await peer.RequestAsync("session.mutate");
        Assert.Equal("open", request.Params.GetProperty("expected_subscription_id").GetString());
        await peer.ResultAsync(request, new { session_id = "chat", operation = "rename", revision = 1, title = "fresh" });
        Assert.Equal("fresh", (await accepted).GetProperty("title").GetString());
    }

    [Fact]
    public async Task TranscriptFallbackCannotRetargetTheReviewedSelection()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client, paging: true);
        bool applied = false;
        var opening = client.OpenNamedAsync("reviewed", false, Token, _ => applied = true, 10);
        var resume = await peer.RequestAsync("session.resume");
        Assert.True(resume.Params.GetProperty("omit_messages").GetBoolean());
        await peer.ResultAsync(resume, Snapshot("chat", "reviewed", omitted: true));
        var transcript = await peer.RequestAsync("session.transcript");
        await peer.SendAsync(new { jsonrpc = "2.0", id = transcript.Id, error = new { code = -32601, message = "unknown_method" } });
        var fallback = await peer.RequestAsync("session.resume");
        Assert.Equal("chat", fallback.Params.GetProperty("session_id").GetString());
        await peer.ResultAsync(fallback, Snapshot("other", "reviewed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => opening);
        Assert.False(applied);
        Assert.Throws<InvalidOperationException>(() => client.PrepareRename("other"));
    }

    [Theory]
    [InlineData("chat", 6, 1)]
    [InlineData("child", 8, 1)]
    [InlineData("child", 6, 2)]
    public async Task InvalidBranchReceiptsRequireExplicitRecoveryWithTheOriginalRequest(string child, int revision, int generation)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await Connect(server, client);
        await peer.MountAsync(client);
        var branch = client.BranchAsync(client.PrepareBranch("chat"), "Copy", Token);
        var initial = await peer.RequestAsync("session.mutate");
        await peer.ResultAsync(initial, new
        {
            operation = "branch", session_id = "chat", branched_session_id = child, revision, execution_generation = generation
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => branch);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BranchAsync("chat", "Other", cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => client.PrepareRename("chat"));
        var retry = client.BranchAsync(client.PrepareBranch("chat"), "Copy", Token);
        var repeated = await peer.RequestAsync("session.mutate");
        Assert.Equal(initial.Params.GetRawText(), repeated.Params.GetRawText());
        await peer.ResultAsync(repeated, new { operation = "branch", session_id = "chat", branched_session_id = "child", revision = 6 });
        Assert.Equal("child", await retry);
    }
}
