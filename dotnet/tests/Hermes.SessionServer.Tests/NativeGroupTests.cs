using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Hermes.Application;
using Hermes.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Hermes.SessionServer.Tests;

public sealed class NativeGroupTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;
    static readonly string[] Profiles = ["alpha", "beta"];

    [Fact]
    public async Task DisabledByDefaultAndCannotActivateUnconfiguredProfiles()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using (var client = await api.ConnectAsync())
        {
            var caps = await client.GroupCapabilitiesAsync(Token);
            Assert.False(caps.Driver);
            Assert.Empty(caps.Profiles);
            await Assert.ThrowsAsync<GatewayRpcException>(() => client.CreateGroupAsync("blocked", Profiles, cancellationToken: Token));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(groupProfiles: ["test", "../other"]));
    }

    [Fact]
    public async Task MemberSelectionAndRoomDataStayWithinTheServerAllowlist()
    {
        await using var provider = await GroupProvider.StartAsync();
        await using var api = new LocalApi();
        provider.Configure(api, "alpha", "beta", "private");
        await api.StartAsync(groupProfiles: Profiles);
        await using var client = await api.ConnectAsync();
        var events = new Events(client);
        var caps = await client.GroupCapabilitiesAsync(Token);
        Assert.True(caps.Driver);
        Assert.Equal(Profiles, caps.Profiles);
        Assert.Contains("groups.stop", caps.Methods);
        await Assert.ThrowsAsync<GatewayRpcException>(() =>
            client.CreateGroupAsync("forbidden", ["alpha", "private"], cancellationToken: Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.RequestAsync("groups.create", new
        {
            room_id = "external", name = "foreign", members = new object[]
            {
                new { member_id = "alpha", profile = "alpha", handle = "alpha" },
                new { member_id = "beta", profile = "beta", handle = "beta", target = new { kind = "peer", profile = "beta" } }
            }
        }, Token));
        var room = await client.CreateGroupAsync("Review", Profiles, "team", Token);
        Assert.Equal(room.Id, (await client.CreateGroupAsync("Review", Profiles, "team", Token)).Id);
        Assert.Equal(room.Id, Assert.Single(await client.ListGroupsAsync(Token)).Id);
        var sent = await client.SendGroupAsync(room.Id, "first message", "stable", Token);
        var state = await WaitIdleAsync(client, events, room.Id);
        Assert.Equal(["message.user", "message.member", "message.member", "turn.settled"], state.Events.Select(e => e.Kind));
        Assert.Equal(["response-alpha", "response-beta"], state.Events.Where(e => e.Kind == "message.member").Select(e => e.Text));
        Assert.Equal(["alpha", "beta"], provider.Calls.Select(call => call.GetProperty("model").GetString()));
        Assert.All(provider.Calls, call =>
        {
            Assert.DoesNotContain("private-instructions", call.GetRawText());
            Assert.DoesNotContain("hidden-history", call.GetRawText());
            Assert.False(call.TryGetProperty("tools", out _));
            Assert.Contains("first message", call.GetRawText());
        });
        Assert.Contains("response-alpha", provider.Calls.Last().GetRawText());
        Assert.Equal(sent.Id, (await client.SendGroupAsync(room.Id, "first message", "stable", Token)).Id);
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.SendGroupAsync(room.Id, "different", "stable", Token));
        Assert.Equal(2, provider.Calls.Count);
        await client.SendGroupAsync(room.Id, "@beta review", cancellationToken: Token);
        var result = await WaitIdleAsync(client, events, room.Id, state.LastSequence);
        Assert.Equal(["message.user", "message.member", "turn.settled"], result.Events.Select(e => e.Kind));
        Assert.Equal("beta", result.Events[1].Actor);
        Assert.Equal(3, provider.Calls.Count);
        Assert.Empty(await client.ListAsync(cancellationToken: Token));
        foreach (var name in Profiles)
        {
            using var member = new AgentHost(new Profile(api.Root.FullName, name));
            Assert.Equal("Private", Assert.Single(member.Store.List()).Title);
        }
    }

    [Fact]
    public async Task LogRestoresOnlyWithMatchingProfilesAndProviderSettings()
    {
        await using var provider = await GroupProvider.StartAsync();
        await using var api = new LocalApi();
        provider.Configure(api, "alpha", "beta", "gamma");
        await api.StartAsync(groupProfiles: Profiles);
        await using (var client = await api.ConnectAsync())
        {
            var events = new Events(client);
            await client.CreateGroupAsync("Review", Profiles, "team", Token);
            await client.SendGroupAsync("team", "@alpha first", "stable", Token);
            await WaitIdleAsync(client, events, "team");
        }
        await api.StartAsync(groupProfiles: ["beta", "alpha"]);
        await using (var same = await api.ConnectAsync())
        {
            Assert.Equal(3, (await same.GetGroupAsync("team", cancellationToken: Token)).LastSequence);
            await same.SendGroupAsync("team", "@alpha first", "stable", Token);
            Assert.Single(provider.Calls);
        }
        await api.StartAsync(groupProfiles: ["alpha", "gamma"]);
        await using (var other = await api.ConnectAsync())
        {
            Assert.Empty(await other.ListGroupsAsync(Token));
            await Assert.ThrowsAsync<GatewayRpcException>(() => other.GetGroupAsync("team", cancellationToken: Token));
        }

        var alpha = new Profile(api.Root.FullName, "alpha");
        alpha.Save(alpha.Load() with { Model = "new-model" });
        await api.StartAsync(groupProfiles: Profiles);
        await using var changed = await api.ConnectAsync();
        Assert.Empty(await changed.ListGroupsAsync(Token));
        Assert.Single(provider.Calls);
    }

    [Fact]
    public async Task StopCancelsActiveAndQueuedWorkAndTombstonePreventsRecreation()
    {
        await using var provider = await GroupProvider.StartAsync();
        await using var api = new LocalApi();
        provider.Configure(api, "alpha", "beta");
        await api.StartAsync(groupProfiles: Profiles);
        await using var client = await api.ConnectAsync();
        var room = await client.CreateGroupAsync("Review", Profiles, "team", Token);
        await client.SendGroupAsync(room.Id, "block provider", "active", Token);
        await provider.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        await client.SendGroupAsync(room.Id, "not submitted to provider", "queued", Token);
        Assert.Equal(2, await client.StopGroupAsync(room.Id, Token));
        var stopped = await client.GetGroupAsync(room.Id, cancellationToken: Token);
        Assert.False(stopped.Working);
        Assert.Equal(2, stopped.Events.Count(e => e.Kind == "turn.cancelled"));
        Assert.Single(provider.Calls);
        await client.DisbandGroupAsync(room.Id, Token);
        await client.DisbandGroupAsync(room.Id, Token);
        Assert.Empty(await client.ListGroupsAsync(Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.CreateGroupAsync("Review", Profiles, "team", Token));
        await Assert.ThrowsAsync<GatewayRpcException>(() => client.SendGroupAsync(room.Id, "blocked", cancellationToken: Token));
    }

    static async Task<GatewayGroupState> WaitIdleAsync(GatewayClient client, Events events, string room, long since = 0)
    {
        for (var i = 0; i < 16; i++)
        {
            var state = await client.GetGroupAsync(room, since, Token);
            if (!state.Working) return state;
            await events.NextAsync("groups.changed");
        }
        throw new TimeoutException("Group did not settle.");
    }

    sealed class GroupProvider(WebApplication app) : IAsyncDisposable
    {
        internal readonly ConcurrentQueue<JsonElement> Calls = [];
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal static async Task<GroupProvider> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var provider = new GroupProvider(app);
            app.MapPost("/v1/chat/completions", async (HttpContext context) =>
            {
                var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
                provider.Calls.Enqueue(body);
                if (body.GetRawText().Contains("block provider"))
                {
                    provider.Blocked.TrySetResult();
                    await provider._released.Task.WaitAsync(context.RequestAborted);
                }
                var answer = "response-" + body.GetProperty("model").GetString();
                await context.Response.WriteAsJsonAsync(new
                {
                    choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = answer } } }
                }, context.RequestAborted);
            });
            await app.StartAsync(Token);
            return provider;
        }

        internal void Configure(LocalApi api, params string[] profiles)
        {
            foreach (var name in profiles)
            {
                var profile = new Profile(api.Root.FullName, name);
                profile.Save(new Preferences { Model = name, BaseUrl = app.Urls.Single() + "/v1", Instructions = "private-instructions" });
                using var host = new AgentHost(profile);
                host.Store.Append(host.CreateChat("Private").Id, new("user", "hidden-history"));
            }
        }

        public async ValueTask DisposeAsync()
        {
            _released.TrySetResult();
            await app.DisposeAsync();
        }
    }
}
