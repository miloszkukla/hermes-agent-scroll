using System.Net;
using System.Text.Json;
using Hermes.Gateway;
using Microsoft.Data.Sqlite;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class JobInboxTests
{
    static async Task<string> CreateAsync(ApiFixture api, string prompt = "weather")
    {
        var result = await api.SendAsync(HttpMethod.Post, "/api/jobs", new { name = "Morning", prompt, schedule = "every 2h" });
        return result.GetProperty("job").GetProperty("id").GetString()!;
    }

    static async Task<string> RunAsync(ApiFixture api, string job)
    {
        var result = await api.SendAsync(HttpMethod.Post, $"/api/jobs/{job}/run");
        return result.GetProperty("run").GetProperty("session_id").GetString()!;
    }

    static async Task<GatewayClient> ConnectAsync(ApiFixture api)
    {
        var client = new GatewayClient();
        await client.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
        return client;
    }

    [Fact]
    public async Task OnlyLinkedApiDeliveriesAppearAndReadStateSurvivesTwoClientsAndRestart()
    {
        await using var api = new ApiFixture();
        var personal = api.Host.Routines.Create(new("Personal", "private", "every 1h"));
        var local = await api.Host.Routines.RunNowAsync(personal.Id, Token);
        Assert.NotNull(local.SessionId);
        await api.StartAsync();
        var job = await CreateAsync(api);
        var a = await RunAsync(api, job);
        var b = await RunAsync(api, job);
        Assert.NotEqual(a, b);
        await using (var first = await ConnectAsync(api))
        await using (var second = await ConnectAsync(api))
        {
            var capabilities = await first.RequestAsync("runtime.describe", new { }, Token);
            Assert.Contains("dotnet-session-inbox-v1", capabilities.GetRawText());
            var page = await first.ListInboxAsync(1, Token);
            var item = Assert.Single(page.Items);
            Assert.Equal(2, page.UnreadCount);
            Assert.Equal(job, item.JobId);
            Assert.Equal("Morning", item.JobName);
            Assert.Equal(b, item.SessionId);
            Assert.Equal("hello weather", item.Preview);
            Assert.False(item.Running);
            Assert.True(item.Unread);
            Assert.Equal([b, a], (await second.ListInboxAsync(cancellationToken: Token)).Items.Select(i => i.SessionId));
            Assert.True((await second.ListAsync(b, Token)).Single().Unread);
            Assert.False(await first.SetInboxReadAsync(b, cancellationToken: Token));
            Assert.False(await first.SetInboxReadAsync(b, cancellationToken: Token));
            Assert.False((await second.ListAsync(b, Token)).Single().Unread);
            Assert.Equal(1, (await second.ListInboxAsync(cancellationToken: Token)).UnreadCount);
            var chat = await second.ResumeAsync(b, Token);
            Assert.Equal("hello weather", chat.Messages[^1].Content);
            Assert.False(chat.IsRunning);
            await Assert.ThrowsAsync<GatewayRpcException>(() => first.SetInboxReadAsync(local.SessionId, cancellationToken: Token));
            Assert.True(api.Host.Routines.GetInboxItem(local.Id)!.Unread);
        }

        await api.StopAsync();
        await api.StartAsync();
        await using var reopened = await ConnectAsync(api);
        var saved = await reopened.ListInboxAsync(cancellationToken: Token);
        Assert.Equal(1, saved.UnreadCount);
        Assert.False(saved.Items[0].Unread);
        Assert.True(await reopened.SetInboxReadAsync(b, false, Token));
        Assert.Equal(2, (await reopened.ListInboxAsync(cancellationToken: Token)).UnreadCount);
        var history = await api.SendAsync(HttpMethod.Get, $"/api/jobs/{job}/history");
        Assert.Equal([b, a], history.GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("session_id").GetString()));
        Assert.Equal(3, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task ActiveJobsAreNotInboxItemsAndFailedDeliveriesRetainTheirOwnChat()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var job = await CreateAsync(api, "hold");
        await using var client = await ConnectAsync(api);
        var pending = RunAsync(api, job);
        try
        {
            await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Empty((await client.ListInboxAsync(cancellationToken: Token)).Items);
            var history = await api.SendAsync(HttpMethod.Get, $"/api/jobs/{job}/history");
            Assert.Equal(JsonValueKind.Null, history.GetProperty("runs")[0].GetProperty("session_id").ValueKind);
            var busy = Assert.Single(await client.ListAsync(cancellationToken: Token));
            Assert.True(busy.IsRunning);
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.SetInboxReadAsync(busy.Id, cancellationToken: Token));
        }
        finally { api.Provider.Release.TrySetResult(); }
        var chat = await pending;
        var failed = await RunAsync(api, await CreateAsync(api, "fail"));
        var items = (await client.ListInboxAsync(cancellationToken: Token)).Items;
        Assert.Equal([failed, chat], items.Select(i => i.SessionId));
        Assert.Contains("could not complete", items[0].Preview);
        Assert.DoesNotContain("unsafe-fixture-key", items[0].Preview);
    }

    [Theory]
    [InlineData("personal")]
    [InlineData("ordinary")]
    [InlineData("branch")]
    [InlineData("deleted-chat")]
    [InlineData("deleted-job")]
    public async Task MissingOrReassignedChatsNeverGrantInboxAccess(string scenario)
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var job = await CreateAsync(api);
        var chat = await RunAsync(api, job);
        string target = chat;
        switch (scenario)
        {
            case "personal": target = api.Host.CreateChat("Personal").Id; break;
            case "ordinary": target = await api.NewSessionAsync(); break;
            case "branch":
                var branch = await api.SendAsync(HttpMethod.Post, $"/api/sessions/{chat}/fork", expected: HttpStatusCode.Created);
                target = branch.GetProperty("session").GetProperty("id").GetString()!;
                break;
            case "deleted-chat": await api.SendAsync(HttpMethod.Delete, $"/api/sessions/{chat}"); break;
            case "deleted-job": await api.SendAsync(HttpMethod.Delete, $"/api/jobs/{job}"); break;
        }
        if (target != chat)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(api.Host.Profile.Home, "api-routines.db"), Pooling = false
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE routine_inbox SET session_id = $id";
            command.Parameters.AddWithValue("$id", target);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using var client = await ConnectAsync(api);
        var page = await client.ListInboxAsync(cancellationToken: Token);
        Assert.Empty(page.Items);
        Assert.Equal(0, page.UnreadCount);
        foreach (var id in new[] { chat, target }.Distinct())
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.SetInboxReadAsync(id, cancellationToken: Token));
        if (scenario != "deleted-job")
        {
            var history = await api.SendAsync(HttpMethod.Get, $"/api/jobs/{job}/history");
            Assert.Equal(JsonValueKind.Null, history.GetProperty("runs")[0].GetProperty("session_id").ValueKind);
        }
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task InboxValidatesProfileScopeAndRejectsWorkspaceOwners()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var chat = await RunAsync(api, await CreateAsync(api));
        await using (var viewer = await ConnectAsync(api))
        {
            foreach (var args in new object[] { new { profile = "other" }, new { limit = true }, new { limit = 0 },
                         new { limit = 201 }, new { include_private = true } })
                await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.RequestAsync("inbox.list", args, Token));
            foreach (var args in new object[] { new { profile = "other", session_id = chat },
                         new { session_id = chat, read = "yes" }, new { session_id = chat, all = true }, new { session_id = 1 } })
                await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.RequestAsync("inbox.read", args, Token));
            Assert.True(Assert.Single((await viewer.ListInboxAsync(cancellationToken: Token)).Items).Unread);
        }
        await api.StopAsync();

        var workspace = Directory.CreateTempSubdirectory("hermes-job-scope-");
        try
        {
            await api.StartAsync(approvedWorkspace: workspace.FullName);
            await using var client = await ConnectAsync(api);
            var caps = await client.RequestAsync("runtime.describe", new { }, Token);
            Assert.DoesNotContain("dotnet-session-inbox-v1", caps.GetRawText());
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.ListInboxAsync(cancellationToken: Token));
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.SetInboxReadAsync(chat, cancellationToken: Token));
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.ResumeAsync(chat, Token));
        }
        finally { workspace.Delete(true); }
    }
}
