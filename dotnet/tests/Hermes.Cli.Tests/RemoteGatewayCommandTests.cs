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
