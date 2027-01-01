using System.Collections.Concurrent;
using Hermes.Gateway.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hermes.Cli.Tests;

public sealed class RemoteGatewayCommandTests
{
    private static async Task<CliResult> RunAsync(CliFixture fixture, Dictionary<string, string> env, params string[] args)
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(TextReader.Null, output, diagnostics)
        {
            GetApiKey = () => throw new InvalidOperationException("The local gateway key must never be used remotely."),
            RemoteVariable = name => env.GetValueOrDefault(name)
        };
        var code = await app.RunAsync(["--home", fixture.Root, .. args, "--json"], fixture.Token);
        var result = new CliResult(code, output.ToString(), diagnostics.ToString());
        foreach (var secret in env.Values)
            Assert.DoesNotContain(secret, result.Out + result.Error);
        return result;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoveryNeverSendsLoginAndListConnectsUsingExplicitRemoteCredentials(bool session)
    {
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { GatewayExecutable = Path.Combine(f.Root, "not-installed") });
        var env = new Dictionary<string, string>
        {
            [session ? "HERMES_REMOTE_SESSION_TOKEN" : "HERMES_REMOTE_BEARER_TOKEN"] = "remote-credential-value",
            ["HERMES_REMOTE_CF_ACCESS_CLIENT_ID"] = "proxy-client-id",
            ["HERMES_REMOTE_CF_ACCESS_CLIENT_SECRET"] = "proxy-client-credential",
            ["HERMES_REMOTE_X_API_KEY"] = "proxy-key"
        };
        var seen = new ConcurrentQueue<(string Auth, string Session, string Id, string Secret, string Key)>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            app.MapGet("/shared/api/status", (HttpContext context) =>
            {
                var h = context.Request.Headers;
                seen.Enqueue((h.Authorization.ToString(), h["X-Hermes-Session-Token"].ToString(),
                    h["CF-Access-Client-Id"].ToString(), h["CF-Access-Client-Secret"].ToString(), h["X-Api-Key"].ToString()));
                return new
                {
                    version = "0.19.1", gateway_running = true, auth_required = true,
                    auth_providers = new[] { "session-token" }, auth_flows = new[] { "cookie" }
                };
            });
            app.MapPost("/shared/api/auth/ws-ticket", () => new { ticket = "fake-ticket", ttl_seconds = 30 });
        }, "/shared");

        string url = server.BaseUrl.AbsoluteUri;
        var discover = await RunAsync(f, env, "gateway", "discover", "--remote", url);
        Assert.True(discover.Code == 0, discover.Error);
        Assert.Equal("0.19.1", discover.Json.GetProperty("version").GetString());
        Assert.True(discover.Json.GetProperty("gatewayRunning").GetBoolean());
        Assert.Equal(("", "", "proxy-client-id", "proxy-client-credential", "proxy-key"), Assert.Single(seen));
        seen.Clear();

        var list = RunAsync(f, env, "gateway", "list", "--remote", url);
        var handshake = server.HandshakeAsync("fake-ticket");
        if (await Task.WhenAny(handshake, list) == list)
            Assert.Fail("Unexpected early exit: " + (await list).Error);
        var peer = await handshake.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        var live = await peer.RequestAsync("session.list");
        await peer.ResultAsync(live, new { sessions = new[] { new { session_id = "one", title = "Remote", message_count = 1 } } });
        var stored = await peer.RequestAsync("session.list");
        await peer.ResultAsync(stored, new { sessions = Array.Empty<object>() });
        var result = await list;
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal("Remote", Assert.Single(result.Json.EnumerateArray()).GetProperty("title").GetString());
        var call = Assert.Single(seen);
        Assert.Equal(session ? "" : "Bearer remote-credential-value", call.Auth);
        Assert.Equal(session ? "remote-credential-value" : "", call.Session);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoteContextUsesOnlyTheOwnerReportAndDistinguishesAColdChat(bool cold)
    {
        using var f = new CliFixture();
        var env = new Dictionary<string, string> { ["HERMES_REMOTE_SESSION_TOKEN"] = "remote-only-credential" };
        await using var server = await TestGateway.StartAsync(app =>
        {
            app.MapGet("/api/status", () => new
            {
                version = "0.19.1", gateway_running = true, auth_required = true,
                auth_providers = new[] { "session-token" }, auth_flows = new[] { "cookie" }
            });
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = "fake-ticket", ttl_seconds = 30 });
        });

        var task = RunAsync(f, env, "gateway", "context", "room", "--remote", server.BaseUrl.AbsoluteUri);
        var handshake = server.HandshakeAsync("fake-ticket");
        if (await Task.WhenAny(handshake, task) == task)
            Assert.Fail("Unexpected early exit. " + (await task).Error);
        var peer = await handshake.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        var call = await peer.RequestAsync("session.context_breakdown");
        Assert.Equal("room", call.Params.GetProperty("session_id").GetString());
        await peer.ResultAsync(call, new
        {
            session_id = "room", context_max = cold ? 0 : 2000, context_used = cold ? 0 : 160,
            context_percent = cold ? 0 : 8, context_source = "provider_usage",
            context_estimated = false, estimated_total = cold ? 0 : 150,
            categories = cold ? Array.Empty<object>() : [new { id = "conversation", tokens = 150,
                color = "var(--context-usage-conversation)", label = "Untrusted remote label" }]
        });

        var result = await task;
        Assert.True(result.Code == 0, result.Error);
        if (cold) Assert.False(result.Json.GetProperty("available").GetBoolean());
        else
        {
            Assert.False(result.Json.GetProperty("hasBudgetDetails").GetBoolean());
            Assert.Equal(160, result.Json.GetProperty("contextUsed").GetInt32());
            Assert.Equal(150, result.Json.GetProperty("estimatedTotal").GetInt32());
            Assert.DoesNotContain("Untrusted", result.Out);
            Assert.Contains("Conversation", result.Out);
        }
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("read")]
    [InlineData("unread")]
    [InlineData("todos")]
    public async Task RemoteActivityReportsOnlyAcknowledgedFields(string action)
    {
        using var f = new CliFixture();
        var env = new Dictionary<string, string> { ["HERMES_REMOTE_SESSION_TOKEN"] = "remote-only-credential" };
        await using var server = await TestGateway.StartAsync(app =>
        {
            app.MapGet("/api/status", () => new
            {
                version = "0.19.1", gateway_running = true, auth_required = true,
                auth_providers = new[] { "session-token" }, auth_flows = new[] { "cookie" }
            });
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = "activity-ticket", ttl_seconds = 30 });
        });
        string[] fields = action == "inbox" ? [] : ["room"];
        var command = RunAsync(f, env, ["gateway", action, .. fields, "--remote", server.BaseUrl.AbsoluteUri]);
        var peer = await server.HandshakeAsync("activity-ticket").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        if (action == "inbox")
        {
            var call = await peer.RequestAsync("inbox.list");
            Assert.Equal(50, call.Params.GetProperty("limit").GetInt32());
            await peer.ResultAsync(call, new
            {
                unread_count = 1, items = new[] { new { session_id = "room", job_id = "job", job_name = "Nightly",
                    preview = "Report", delivered_at = 3600, unread = true, running = false, details = "private-metadata" } }
            });
        }
        else if (action == "todos")
        {
            var call = await peer.RequestAsync("session.resume");
            Assert.True(call.Params.GetProperty("omit_messages").GetBoolean());
            await peer.ResultAsync(call, new
            {
                session_id = "room", subscription_id = "sub", replay_epoch = "e", running = true,
                revision = 4, last_sequence = 1, execution_generation = 2,
                messages = new[] { new { role = "user", content = "private-message" } },
                todo_state = new { revision = 6, todos = new object[]
                {
                    new { id = "build", content = "Build λ", status = "in_progress" },
                    new { id = "check", content = "Run checks", status = "pending", parent = "build" }
                } }
            });
        }
        else
        {
            var call = await peer.RequestAsync("inbox.read");
            Assert.Equal("room", call.Params.GetProperty("session_id").GetString());
            Assert.Equal(action == "read", call.Params.GetProperty("read").GetBoolean());
            await peer.ResultAsync(call, new { session_id = "room", unread = action == "unread", extra = "private-state" });
        }
        var result = await command.WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        Assert.True(result.Code == 0, result.Error);
        Assert.DoesNotContain("private-", result.Out + result.Error);
        Assert.DoesNotContain("activity-ticket", result.Out + result.Error);
        if (action == "inbox")
        {
            Assert.Equal(1, result.Json.GetProperty("unreadCount").GetInt32());
            var item = Assert.Single(result.Json.GetProperty("items").EnumerateArray());
            Assert.Equal("room", item.GetProperty("sessionId").GetString());
            Assert.True(item.GetProperty("unread").GetBoolean());
            Assert.Equal("Report", item.GetProperty("preview").GetString());
        }
        else if (action == "todos")
        {
            Assert.Equal("room", result.Json.GetProperty("sessionId").GetString());
            Assert.True(result.Json.GetProperty("running").GetBoolean());
            Assert.Equal(6, result.Json.GetProperty("revision").GetInt32());
            Assert.Equal("build", result.Json.GetProperty("todos")[1].GetProperty("parent").GetString());
        }
        else
        {
            Assert.Equal("room", result.Json.GetProperty("sessionId").GetString());
            Assert.Equal(action == "unread", result.Json.GetProperty("unread").GetBoolean());
        }
    }

    [Fact]
    public async Task RemoteChatCannotChangeLocalPauseOrReceiveOperatorReasons()
    {
        using var f = new CliFixture();
        await f.Ok("pause", "--reason", "operator-private");
        await using var server = await TestGateway.StartAsync(app =>
        {
            app.MapGet("/api/status", () => new
            {
                version = "0.19.1", gateway_running = true, auth_required = true,
                auth_providers = new[] { "session-token" }, auth_flows = new[] { "cookie" }
            });
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = "pause-ticket", ttl_seconds = 30 });
        });
        using var source = new StringReader("/pause off\n/pause private note\n/quit\n");
        using var output = new StringWriter();
        using var log = new StringWriter();
        var app = new CliApplication(source, output, log, terminal: true)
        {
            RemoteVariable = name => name == "HERMES_REMOTE_SESSION_TOKEN" ? "remote-only-credential" : null
        };
        var task = app.RunAsync(["--home", f.Root, "chat", "--gateway", "-r", "room", "--remote", server.BaseUrl.AbsoluteUri], f.Token);
        var peer = await server.HandshakeAsync("pause-ticket").WaitAsync(TimeSpan.FromSeconds(15), f.Token);
        var call = await peer.RequestAsync("session.resume");
        await peer.ResultAsync(call, new
        {
            session_id = "room", subscription_id = "sub", replay_epoch = "e", running = false,
            revision = 4, last_sequence = 1, execution_generation = 2, messages = Array.Empty<object>()
        });
        Assert.Equal(0, await task.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(2, log.ToString().Split("No pause command was forwarded.").Length - 1);
        Assert.DoesNotContain("operator-private", output.ToString() + log);
        Assert.Equal("operator-private", (await f.Ok("pause", "status", "--json")).Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ConflictsAndMissingCredentialsFailBeforeContactingAnyGateway()
    {
        using var f = new CliFixture();
        string url = "https://gateway.invalid";
        Assert.Equal(2, (await RunAsync(f, [], "gateway", "list", "--remote", url)).Code);
        Assert.Equal(2, (await RunAsync(f, [], "gateway", "discover", "--remote", url, "--origin", url)).Code);
        Assert.Equal(2, (await RunAsync(f, [], "gateway", "attach", "--remote", url)).Code);
        Assert.Equal(2, (await RunAsync(f, [], "chat", "--remote", url)).Code);
        Assert.Equal(2, (await RunAsync(f, [], "gateway", "discover")).Code);
        var invalid = new Dictionary<string, string>
        {
            ["HERMES_REMOTE_SESSION_TOKEN"] = "session-synthetic",
            ["HERMES_REMOTE_BEARER_TOKEN"] = "bearer-synthetic"
        };
        Assert.Equal(2, (await RunAsync(f, invalid, "gateway", "chat", "--remote", url)).Code);
        invalid["HERMES_REMOTE_CF_ACCESS_CLIENT_SECRET"] = "unpaired-access-secret";
        Assert.Equal(2, (await RunAsync(f, invalid, "gateway", "discover", "--remote", url)).Code);
    }
}
