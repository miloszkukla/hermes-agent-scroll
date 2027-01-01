using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class SessionSelectionTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task Refused(string reason, Func<Task> operation)
    {
        var problem = await Assert.ThrowsAsync<GatewayRpcException>(operation);
        Assert.Equal(reason, problem.Message);
    }

    [Fact]
    public async Task SimultaneousExclusiveCreationDoesNotAdoptTheOtherViewersChat()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var first = await api.ConnectAsync();
        await using var second = await api.ConnectAsync();
        Assert.True(first.SupportsExclusiveCreate);
        async Task<GatewaySnapshot?> Attempt(GatewayClient client, string name)
        {
            try { return await client.CreateNamedAsync(name, Token, source: "cli"); }
            catch (GatewayRpcException error) when (error.Message == "title_conflict") { return null; }
        }
        var attempts = await Task.WhenAll(Attempt(first, "   Cafe\u0301    project "), Attempt(second, "CAFÉ PROJECT"));
        var winner = Assert.Single(attempts.OfType<GatewaySnapshot>());
        Assert.True(winner.NamedCreated);
        Assert.Empty(winner.Messages);
        Assert.Equal(winner.Id, Assert.Single(api.Registry.List()).Id);
        Assert.Equal("cli", winner.Info.GetProperty("source").GetString());
        var reopened = await second.OpenNamedAsync("Café Project", true, Token);
        Assert.False(reopened.NamedCreated);
        Assert.Equal(winner.Id, reopened.Id);
        await Refused("title_conflict", () => second.CreateNamedAsync("Café project", Token));
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task AnExplicitNewChatTitleIsDistinctFromUntitledPlaceholders()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        await client.CreateAsync(cancellationToken: Token);
        await client.CreateAsync(cancellationToken: Token);
        Assert.Null(await client.ResolveSessionAsync("New chat", Token));
        var named = await client.CreateNamedAsync("New chat", Token);
        await client.SubmitAsync(named.Id, "first message", cancellationToken: Token);
        await events.NextAsync("message.complete");
        Assert.Equal("New chat", api.Registry.Get(named.Id)!.Title);
        Assert.Equal(named.Id, (await client.OpenNamedAsync("new chat", false, Token)).Id);
        Assert.Equal(3, (await client.ListAsync(cancellationToken: Token)).Count);
        await client.ArchiveAsync(named.Id, true, Token);
        Assert.Null(await client.ResolveSessionAsync("New chat", Token));
        await Refused("title_conflict", () => client.CreateNamedAsync("New chat", Token));
    }

    [Fact]
    public async Task PreparedBranchCopiesOnlyTheReviewedPrefixAndConflictsLeaveNoChild()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var parent = await client.CreateNamedAsync("Research", Token, source: "cli");
        await Refused("invalid_params", () => client.BranchAsync(client.PrepareBranch(parent.Id), "empty", Token));
        await client.SubmitAsync(parent.Id, "one", cancellationToken: Token);
        await events.NextAsync("message.complete");
        await client.SubmitAsync(parent.Id, "two", cancellationToken: Token);
        await events.NextAsync("message.complete");
        parent = await client.ResumeAsync(parent.Id, Token);
        Assert.Equal(4, parent.Messages.Count);
        await Refused("invalid_params", () => client.BranchAsync(client.PrepareBranch(parent.Id, long.MaxValue), "bad cut", Token));
        var through = parent.Messages[1].Sequence;
        Assert.True(through > 0);
        string child = await client.BranchAsync(client.PrepareBranch(parent.Id, through), "Edited copy", Token);
        var copy = await client.OpenNamedAsync("Edited copy", false, Token, pageLimit: 1);
        Assert.Equal(child, copy.Id);
        Assert.Equal("cli", copy.Info.GetProperty("source").GetString());
        var stored = await client.ResumeAsync(child, Token);
        Assert.Equal(["one", "Hello world."], stored.Messages.Select(s => s.Content));
        Assert.DoesNotContain(stored.Messages, m => m.Sequence == through);
        await Refused("title_conflict", () => client.BranchAsync(client.PrepareBranch(parent.Id), "Edited COPY", Token));
        await Refused("title_conflict", () => client.RenameAsync(client.PrepareRename(parent.Id), "edited copy", Token));
        Assert.Equal(2, api.Registry.List().Count);
        Assert.Equal("Research", api.Registry.Get(parent.Id)!.Title);
        var next = await client.BranchAsync(client.PrepareBranch(parent.Id), cancellationToken: Token);
        Assert.Equal("Research #2", api.Registry.Get(next)!.Title);
        Assert.Equal(next, (await client.OpenNamedAsync("Research", false, Token)).Id);
        Assert.Equal(next, (await client.ResolveSessionAsync("Research", Token))!.Id);
        Assert.Equal(parent.Id, (await client.OpenNamedAsync(parent.Id, false, Token)).Id);
        Assert.Equal(4, (await client.ResumeAsync(parent.Id, Token)).Messages.Count);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task LatestSkipsLaunchStubsAndNeverCrossesSurfaceFamilies()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var cli = await client.CreateNamedAsync("finite", Token, source: "oneshot");
        await Refused("not_found", () => client.ResumeLatestAsync("cli", cancellationToken: Token));
        await client.SubmitAsync(cli.Id, "terminal", cancellationToken: Token);
        await events.NextAsync("message.complete");
        var tui = await client.CreateAsync(cancellationToken: Token, source: "tui");
        await client.SubmitAsync(tui.Id, "full screen", cancellationToken: Token);
        await events.NextAsync("message.complete");
        await client.CreateAsync(cancellationToken: Token, source: "cli");
        Assert.Equal(cli.Id, (await client.ResumeLatestAsync("cli", cancellationToken: Token)).Id);
        Assert.Equal(tui.Id, (await client.ResumeLatestAsync("tui", cancellationToken: Token)).Id);
        await Refused("invalid_params", () => client.RequestAsync("session.resume",
            new { session_id = cli.Id, title = "finite" }, Token));
        await Refused("invalid_params", () => client.RequestAsync("session.resume",
            new { session_id = cli.Id, latest = "tui" }, Token));
        await Refused("invalid_params", () => client.RequestAsync("session.resume",
            new { latest = "cli", selection_token = "no-row" }, Token));
    }

    [Fact]
    public async Task SelectionAndNamesAreRestrictedToTheRegistryAndAuthorizedWorkspace()
    {
        await using var api = new LocalApi();
        await api.StartAsync(enableWorkspace: true);
        var unavailable = api.Host.Store.Create("private row", api.Workspace);
        var orphan = api.Host.Store.Create("unregistered", api.Workspace, apiManaged: true);
        var plain = api.Registry.Create("same");
        var moved = api.Registry.Create("moved");
        api.Host.Store.SetWorkspace(moved.Id, api.Workspace);
        await using (var viewer = await api.ConnectAsync())
        {
            foreach (var target in new[] { unavailable.Title, orphan.Title, moved.Title, plain.Title, unavailable.Id, plain.Id })
            {
                Assert.Null(await viewer.ResolveSessionAsync(target, Token));
                await Refused("not_found", () => viewer.OpenNamedAsync(target, false, Token));
            }
            var workspace = await viewer.CreateNamedAsync("same", Token);
            Assert.NotEqual(plain.Id, workspace.Id);
            Assert.Equal(workspace.Id, Assert.Single((await viewer.BrowseAsync(cancellationToken: Token)).Sessions).Id);
        }
        await api.StartAsync();
        var job = api.Registry.CreateJob("scheduled artifact", Guid.NewGuid().ToString("N"));
        await using var second = await api.ConnectAsync();
        Assert.Null(await second.ResolveSessionAsync(job.Title, Token));
        Assert.Equal(plain.Id, (await second.OpenNamedAsync("same", false, Token)).Id);
        var visible = await second.CreateNamedAsync(job.Title, Token);
        Assert.NotEqual(visible.Id, job.Id);
        Assert.Equal(visible.Id, (await second.OpenNamedAsync(job.Title, false, Token)).Id);
    }

    [Fact]
    public async Task StalePickCannotFollowAnUndoRenameAnotherRowOrAnOwnerRestart()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var original = api.Registry.Create("choice");
        var other = api.Registry.Create("choice two");
        var request = new { scope = "stored", limit = 1, query = "choice" };
        string token, cursor;
        await using (var viewer = await api.ConnectAsync())
        {
            var picked = await viewer.ResolveSessionAsync("choice", Token);
            Assert.NotNull(picked);
            Assert.Equal(original.Id, (await viewer.OpenSessionAsync(picked, Token)).Id);
            api.Registry.Update(original.Id, "between", null, null);
            api.Registry.Update(original.Id, original.Title, null, null);
            await Refused("selection_changed", () => viewer.OpenSessionAsync(picked, Token));
            var row = await viewer.RequestAsync("session.list", new { title = original.Title }, Token);
            token = row.GetProperty("sessions")[0].GetProperty("selection_token").GetString()!;
            await Refused("selection_changed", () => viewer.RequestAsync("session.resume",
                new { session_id = other.Id, selection_token = token }, Token));
            var page = await viewer.RequestAsync("session.list", request, Token);
            cursor = page.GetProperty("next_cursor").GetString()!;
            await Refused("invalid_cursor", () => viewer.RequestAsync("session.list",
                new { scope = "stored", cursor, query = "other" }, Token));
        }
        await api.StartAsync();
        await using var reconnect = await api.ConnectAsync();
        await Refused("selection_changed", () => reconnect.RequestAsync("session.resume",
            new { session_id = original.Id, selection_token = token }, Token));
        await Refused("invalid_cursor", () => reconnect.RequestAsync("session.list",
            new { scope = "stored", cursor, query = "choice" }, Token));
    }

    [Fact]
    public async Task AStaleSubscriptionCanRetrieveTheExactReceiptButCannotInitiateANewEdit()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var chat = await viewer.CreateNamedAsync("original", Token);
        var rename = new
        {
            session_id = chat.Id, expected_revision = chat.Revision, expected_subscription_id = chat.SubscriptionId,
            request_id = "once", operation = "rename", payload = new { title = "first" }
        };
        var first = await viewer.RequestAsync("session.mutate", rename, Token);
        var mounted = await viewer.ResumeAsync(chat.Id, Token);
        Assert.NotEqual(chat.SubscriptionId, mounted.SubscriptionId);
        var replay = await viewer.RequestAsync("session.mutate", rename, Token);
        Assert.Equal(first.GetRawText(), replay.GetRawText());
        var stale = rename with { request_id = "new", expected_revision = mounted.Revision, payload = new { title = "stale" } };
        await Refused("selection_changed", () => viewer.RequestAsync("session.mutate", stale, Token));
        Assert.Equal("first", api.Registry.Get(chat.Id)!.Title);
    }

    [Fact]
    public async Task ContinuationsResolveByCreationAndLiteralNamesCannotMatchWildcardsOrBotSiblings()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var root = api.Registry.Create("case_10%");
        var older = api.Registry.Create("case_10% #9");
        var latest = api.Registry.Create("case_10% #3");
        api.Registry.Update(older.Id, null, true, null);
        api.Registry.Create("caseA10any #4");
        var bot = api.Registry.Create("Bot Chat");
        api.Registry.Create("Bot Chat #2");
        await using var viewer = await api.ConnectAsync();
        Assert.Equal(latest.Id, (await viewer.ResolveSessionAsync(root.Title, Token))!.Id);
        Assert.Equal(bot.Id, (await viewer.ResolveSessionAsync(bot.Title, Token))!.Id);
        Assert.Equal(root.Id, (await viewer.ResolveSessionAsync(root.Id, Token))!.Id);
        var page = await viewer.BrowseAsync(root.Title, 1, cancellationToken: Token);
        var ids = new HashSet<string>();
        while (true)
        {
            Assert.True(ids.Add(Assert.Single(page.Sessions).Id));
            if (!page.More) break;
            page = await viewer.BrowseAsync(root.Title, 1, page.NextCursor, Token);
        }
        Assert.True(ids.SetEquals([root.Id, older.Id, latest.Id]));
        api.Registry.Update(latest.Id, null, true, null);
        api.Registry.Create("CASE_10% #3");
        await Refused("title_ambiguous", () => viewer.OpenNamedAsync(root.Title, false, Token));
    }

    [Fact]
    public async Task NamedRequestReplayNeverAdoptsANewHolderOrSilentlyChangesMode()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var first = api.Registry.Create("alias");
        var args = new { source = "cli", title = first.Title, request_id = "only-once" };
        await using (var viewer = await api.ConnectAsync())
        {
            var existing = await viewer.RequestAsync("session.create", args, Token);
            Assert.False(existing.GetProperty("named_created").GetBoolean());
            Assert.Equal(first.Id, existing.GetProperty("session_id").GetString());
            await Refused("request_conflict", () => viewer.RequestAsync("session.create",
                new { source = "cli", title = first.Title, request_id = "only-once", create_only = true }, Token));
        }
        await api.StartAsync();
        api.Registry.Update(first.Id, "retired name", null, null);
        api.Registry.Create("alias");
        await using var second = await api.ConnectAsync();
        await Refused("selection_changed", () => second.RequestAsync("session.create", args, Token));
        api.Registry.Create("Alias");
        await Refused("title_ambiguous", () => second.OpenNamedAsync("alias", false, Token));
        Assert.Empty(api.Provider.Calls);
    }
}
