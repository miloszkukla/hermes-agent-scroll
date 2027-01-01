using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hermes.Gateway.Tests;

public sealed class RemoteGatewayTests
{
    const string AccessId = "CF-Access-Client-Id";
    const string AccessSecret = "CF-Access-Client-Secret";
    const string ApiKey = "X-Api-Key";
    const string Id = "synthetic-client";
    const string Secret = "synthetic-proxy-secret";
    const string ApiToken = "synthetic-api-secret";
    const string Credential = "synthetic-gateway-credential";
    const string Prefix = "/teams/blue";
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static Dictionary<string, string> Headers() => new()
    {
        [AccessId] = Id, [AccessSecret] = Secret, [ApiKey] = ApiToken
    };

    static object Status(bool gated = true, bool native = false) => new
    {
        version = "0.19.1", gateway_running = true, auth_required = gated,
        auth_providers = gated ? new[] { "session-token" } : [],
        auth_flows = native ? new[] { "cookie", "native_pkce" } : []
    };

    sealed record Call(string Method, string Target, string Session, string Authorization, string ClientId,
        string ProxySecret, string Key, string Cookie);

    static void Capture(WebApplication app, ConcurrentQueue<Call> calls) => app.Use(async (context, next) =>
    {
        var request = context.Request;
        var headers = request.Headers;
        calls.Enqueue(new Call(request.Method, request.Path + request.QueryString.ToString(),
            headers["X-Hermes-Session-Token"].ToString(), headers.Authorization.ToString(),
            headers[AccessId].ToString(), headers[AccessSecret].ToString(), headers[ApiKey].ToString(),
            headers.Cookie.ToString()));
        await next(context);
    });

    static void Safe(Exception error)
    {
        var text = error.ToString();
        Assert.DoesNotContain(Credential, text);
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(ApiToken, text);
    }

    static async Task HandshakeAsync(TestGateway server, string ticket, Task connect)
    {
        var handshake = server.HandshakeAsync(ticket);
        if (await Task.WhenAny(handshake, connect) == connect) await connect;
        await handshake.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await connect.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Theory]
    [InlineData(true, false, RemoteGatewayAuthentication.SessionToken)]
    [InlineData(true, true, RemoteGatewayAuthentication.Bearer)]
    [InlineData(false, false, RemoteGatewayAuthentication.SessionToken)]
    public async Task DiscoveryPreservesTheProxyPathAndNeverSendsAHermesToken(bool gated, bool interactive,
        RemoteGatewayAuthentication expected)
    {
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet(Prefix + "/api/status", () => Status(gated, interactive));
        }, Prefix);
        var uri = new Uri(server.BaseUrl.AbsoluteUri.TrimEnd('/'));
        var status = await GatewayClient.DiscoverRemoteAsync(uri, Headers(), Token);
        Assert.Equal(server.BaseUrl, status.BaseUrl);
        Assert.Equal("0.19.1", status.Version);
        Assert.True(status.GatewayRunning);
        Assert.True(status.SupportsSessionToken);
        Assert.Equal(gated, status.AuthRequired);
        Assert.Equal(interactive, status.SupportsNativeSignIn);
        Assert.Equal(expected, status.SuggestedAuthentication);
        Assert.Equal(new Call("GET", Prefix + "/api/status", "", "", Id, Secret, ApiToken, ""), Assert.Single(calls));
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(status));
        Assert.DoesNotContain(ApiToken, status.ToString());
    }

    [Theory]
    [InlineData(RemoteGatewayAuthentication.SessionToken, true)]
    [InlineData(RemoteGatewayAuthentication.Bearer, true)]
    [InlineData(RemoteGatewayAuthentication.SessionToken, false)]
    public async Task EveryUpgradeUsesANewTicketAndOnlyTheProxyGetsForwardedToTheSocket(
        RemoteGatewayAuthentication authentication, bool gated)
    {
        var calls = new ConcurrentQueue<Call>();
        var tickets = 0;
        var path = gated ? "/api/auth/ws-ticket" : "/api/webapp/socket-ticket";
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet(Prefix + "/api/status", (HttpContext context) =>
            {
                context.Response.Cookies.Append("untrusted", "must-not-return");
                return Results.Json(Status(gated));
            });
            app.MapPost(Prefix + path, () => new { ticket = $"one-use-{Interlocked.Increment(ref tickets)}", ttl_seconds = 30 });
        }, Prefix);
        var headers = Headers();
        await using var client = new GatewayClient();
        var connect = client.ConnectRemoteAsync(server.BaseUrl, Credential, authentication, headers, Token);
        headers.Clear();
        headers["Authorization"] = "untrusted";
        await HandshakeAsync(server, "one-use-1", connect);
        var scope = client.ConnectionScope;
        Assert.DoesNotContain(Credential, scope);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReconnectAsync("manual-ticket", Token));
        Assert.True(client.IsConnected);
        await HandshakeAsync(server, "one-use-2", client.ReconnectAsync(Token));
        Assert.True(client.IsConnected);
        Assert.Equal(scope, client.ConnectionScope);
        var session = authentication == RemoteGatewayAuthentication.SessionToken ? Credential : "";
        var bearer = authentication == RemoteGatewayAuthentication.Bearer ? "Bearer " + Credential : "";
        var expected = new[]
        {
            new Call("GET", Prefix + "/api/status", session, bearer, Id, Secret, ApiToken, ""),
            new Call("POST", Prefix + path + (gated ? "" : "?socket=gateway"), session, bearer, Id, Secret, ApiToken, ""),
            new Call("GET", Prefix + "/api/ws", "", "", Id, Secret, ApiToken, "")
        };
        Assert.Equal(expected.Concat(expected), calls);
    }

    [Fact]
    public async Task ANewEndpointCannotReuseAnExistingLoginAndAChangedGateStopsReconnect()
    {
        bool gated = true;
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet("/api/status", () => Status(gated));
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = "first", ttl_seconds = 30 });
        });
        await using var client = new GatewayClient();
        await HandshakeAsync(server, "first", client.ConnectRemoteAsync(server.BaseUrl, Credential, cancellationToken: Token));
        var other = new Uri(server.BaseUrl, "other");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ConnectRemoteAsync(other, Credential, cancellationToken: Token));
        Assert.True(client.IsConnected);
        gated = false;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.ReconnectAsync(Token));
        Safe(error);
        Assert.False(client.IsConnected);
        Assert.Equal(["/api/status", "/api/auth/ws-ticket", "/api/ws", "/api/status"], calls.Select(call => call.Target));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task RejectedTicketsNeverFallBackToAReusableTokenInTheSocketUrl(int status)
    {
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet("/api/status", () => Status(false));
            app.MapPost("/api/webapp/socket-ticket", () => Results.Text(Credential + Secret, statusCode: status));
        });
        await using var client = new GatewayClient();
        var error = await Record.ExceptionAsync(() =>
            client.ConnectRemoteAsync(server.BaseUrl, Credential, proxyHeaders: Headers(), cancellationToken: Token));
        Assert.NotNull(error);
        if (status is 401 or 403) Assert.IsType<UnauthorizedAccessException>(error);
        else if (status is 404 or 405) Assert.IsType<NotSupportedException>(error);
        else Assert.IsType<IOException>(error);
        Safe(error);
        Assert.False(client.IsConnected);
        Assert.Equal(["/api/status", "/api/webapp/socket-ticket?socket=gateway"], calls.Select(call => call.Target));
    }

    [Theory]
    [InlineData("api/status")]
    [InlineData("api/auth/ws-ticket")]
    [InlineData("api/ws")]
    public async Task RedirectsAreNeverFollowedAtAnyStage(string redirectAt)
    {
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/" + redirectAt)
                    context.Response.Redirect("/other/" + Secret, preserveMethod: true, permanent: false);
                else await next(context);
            });
            app.MapGet("/api/status", () => Status());
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = "private-ticket", ttl_seconds = 30 });
        });
        await using var client = new GatewayClient();
        var error = await Record.ExceptionAsync(() =>
            client.ConnectRemoteAsync(server.BaseUrl, Credential, proxyHeaders: Headers(), cancellationToken: Token));
        Assert.NotNull(error);
        Safe(error);
        Assert.DoesNotContain("private-ticket", error.ToString());
        Assert.Equal("/" + redirectAt, calls.Last().Target);
        Assert.DoesNotContain(calls, call => call.Target.StartsWith("/other", StringComparison.Ordinal));
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData("https://user:password@127.0.0.1:9/")]
    [InlineData("https://127.0.0.1:9/../teams")]
    [InlineData("https://127.0.0.1:9/teams//child")]
    [InlineData("https://127.0.0.1:9/teams/%2fchild")]
    [InlineData("https://127.0.0.1:9/teams/%2E%2E")]
    [InlineData("https://127.0.0.1:9/teams?token=" + Credential)]
    [InlineData("https://127.0.0.1:9/teams#fragment")]
    [InlineData("http://gateway.invalid/teams")]
    [InlineData("wss://127.0.0.1:9/api/ws")]
    [InlineData("relative/path")]
    public async Task AmbiguousOrInsecureEndpointsAreRejectedBeforeDiscovery(string address)
    {
        // Even a regression in address validation must never perform a real network lookup.
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            GatewayClient.DiscoverRemoteAsync(new Uri(address, UriKind.RelativeOrAbsolute), Headers(), cancel.Token));
        Safe(error);
    }

    [Theory]
    [InlineData("Authorization", Secret)]
    [InlineData("Proxy-Authorization", Secret)]
    [InlineData("X-Hermes-Session-Token", Secret)]
    [InlineData("X-Hermes-Gateway-Ticket", Secret)]
    [InlineData("Origin", Secret)]
    [InlineData("Host", Secret)]
    [InlineData("Cookie", Secret)]
    [InlineData("Sec-WebSocket-Protocol", Secret)]
    [InlineData("X-Forwarded-Host", Secret)]
    [InlineData("X-Forwarded-For", Secret)]
    [InlineData(AccessId, Id)]
    [InlineData(AccessSecret, Secret)]
    [InlineData(ApiKey, Secret + "\r\nAuthorization: other")]
    [InlineData(ApiKey, "")]
    public async Task OnlyValidAccessProxyHeadersArePermitted(string name, string value)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            GatewayClient.DiscoverRemoteAsync(new Uri("http://127.0.0.1:9"), new Dictionary<string, string> { [name] = value }, Token));
        Safe(error);
    }

    [Fact]
    public async Task DifferentlyCasedDuplicateHeadersAndInvalidCredentialsNeverReachTheServer()
    {
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app => Capture(app, calls));
        var headers = Headers();
        headers["x-api-key"] = Secret;
        var duplicate = await Assert.ThrowsAsync<ArgumentException>(() =>
            GatewayClient.DiscoverRemoteAsync(server.BaseUrl, headers, Token));
        Safe(duplicate);
        await using var client = new GatewayClient();
        foreach (var credential in new[] { "", " ", Credential + "\r\nCookie: abc", new string('x', 8193) })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() =>
                client.ConnectRemoteAsync(server.BaseUrl, credential, cancellationToken: Token));
            Safe(error);
        }
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("https://127.0.0.1:9/secret")]
    [InlineData("ws://127.0.0.1:9/api/ws")]
    [InlineData(Credential)]
    [InlineData(Secret)]
    [InlineData("bad ticket")]
    [InlineData("expired")]
    [InlineData("redirect")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    public async Task MalformedOrRedirectedTicketResponsesNeverReachAnUpgrade(string defect)
    {
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet("/api/status", () => Status());
            app.MapPost("/api/auth/ws-ticket", () => defect switch
            {
                "expired" => Results.Json(new { ticket = "spent", ttl_seconds = 0 }),
                "redirect" => Results.Json(new { ticket = "private", url = "wss://127.0.0.1:9/api/ws" }),
                "duplicate" => Results.Text("""{"ticket":"first","ticket":"second"}"""),
                "oversized" => Results.Json(new { ticket = "private", data = new string('x', 256 * 1024) }),
                _ => Results.Json(new { ticket = defect, ttl_seconds = 30 })
            });
        });
        await using var client = new GatewayClient();
        var error = await Record.ExceptionAsync(() =>
            client.ConnectRemoteAsync(server.BaseUrl, Credential, proxyHeaders: Headers(), cancellationToken: Token));
        Assert.NotNull(error);
        Safe(error);
        Assert.Equal(["/api/status", "/api/auth/ws-ticket"], calls.Select(call => call.Target));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task CancellationWhileWaitingForATicketNeverUpgradesTheSocket()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet("/api/status", () => Status());
            app.MapPost("/api/auth/ws-ticket", async (HttpContext context) =>
            {
                waiting.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
            });
        });
        await using var client = new GatewayClient();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var task = client.ConnectRemoteAsync(server.BaseUrl, Credential, cancellationToken: cancel.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Safe(error);
        Assert.False(client.IsConnected);
        Assert.Equal(["/api/status", "/api/auth/ws-ticket"], calls.Select(call => call.Target));
    }

    [Fact]
    public async Task AProxyReturningItsCachedTicketNeverGetsASecondUpgrade()
    {
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet("/api/status", () => Status());
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = "replayed-private-ticket", ttl_seconds = 30 });
        });
        await using var client = new GatewayClient();
        await HandshakeAsync(server, "replayed-private-ticket",
            client.ConnectRemoteAsync(server.BaseUrl, Credential, cancellationToken: Token));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.ReconnectAsync(Token));
        Assert.DoesNotContain("replayed-private-ticket", error.ToString());
        Assert.False(client.IsConnected);
        Assert.Single(calls, call => call.Target == "/api/ws");
        Assert.Equal(2, calls.Count(call => call.Target == "/api/auth/ws-ticket"));
    }

    [Theory]
    [InlineData("html")]
    [InlineData("missing-mode")]
    [InlineData("duplicate-mode")]
    [InlineData("malformed-mode")]
    [InlineData("reflected-secret")]
    public async Task MalformedStatusIsNeverUsedForCredentialSelection(string defect)
    {
        var calls = new ConcurrentQueue<Call>();
        await using var server = await TestGateway.StartAsync(app =>
        {
            Capture(app, calls);
            app.MapGet("/api/status", () => defect switch
            {
                "html" => Results.Text("<html>" + Secret + "</html>"),
                "missing-mode" => Results.Json(new { version = "1" }),
                "duplicate-mode" => Results.Text("""{"version":"1","auth_required":true,"auth_required":false}"""),
                "malformed-mode" => Results.Json(new { version = "1", auth_required = "true" }),
                _ => Results.Json(new { version = Secret, auth_required = true })
            });
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            GatewayClient.DiscoverRemoteAsync(server.BaseUrl, Headers(), Token));
        Safe(error);
        Assert.Equal("/api/status", Assert.Single(calls).Target);
    }

    [Fact]
    public async Task LocalDraftScopeFollowsTheServerPathAndExcludesRotatedCredentials()
    {
        var ticket = 0;
        await using var server = await TestGateway.StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/blue", out var rest) ||
                    context.Request.Path.StartsWithSegments("/red", out rest))
                    context.Request.Path = rest;
                await next(context);
            });
            app.UseRouting();
            app.MapGet("/api/status", () => Status());
            app.MapPost("/api/auth/ws-ticket", () => new { ticket = $"ticket-{Interlocked.Increment(ref ticket)}", ttl_seconds = 30 });
        });
        async Task<string> Scope(string path, string credential, int expected)
        {
            await using var client = new GatewayClient();
            await HandshakeAsync(server, $"ticket-{expected}",
                client.ConnectRemoteAsync(new Uri(server.BaseUrl, path), credential, cancellationToken: Token));
            return client.ConnectionScope;
        }
        var blue = await Scope("blue", Credential, 1);
        Assert.NotEqual(blue, await Scope("red", Credential, 2));
        Assert.Equal(blue, await Scope("blue/", "different-credential", 3));
    }
}
