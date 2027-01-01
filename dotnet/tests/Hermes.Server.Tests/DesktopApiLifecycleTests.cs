using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Hermes.Server.Tests.ApiFixture;
using static System.Net.HttpStatusCode;

namespace Hermes.Server.Tests;

public sealed class DesktopApiLifecycleTests
{
    private static WebhookRoute Route => new("review", "github", "TEST_HOOK_ENV", "Review {event_type} · {repository.name}",
        ["push"], Enabled: true);
    private static DesktopApiSettings Settings => new(0, "LOCAL_API_ENV", [Route]);
    private static Dictionary<string, string> Keys() => new()
    {
        ["LOCAL_API_ENV"] = Key, ["TEST_HOOK_ENV"] = WebhookFixture.Secret
    };

    private static HttpClient Client(Uri address, string? key = Key)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(30)
        };
        if (key != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static async Task<JsonElement> Deliver(HttpClient client, string body, HttpStatusCode expected, string signingKey,
        string route = "review")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/" + route);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Add("X-GitHub-Event", "push");
        byte[] digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes(body));
        request.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexStringLower(digest));
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    [Fact]
    public async Task StartsOnlyOnCommandAndReleasesItsAgentOnStop()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var api = new DesktopApi(fixture.Host, name => keys.GetValueOrDefault(name));
        api.Save(Settings);
        api.Validate(api.Settings, checkEnvironment: true);
        Assert.Empty(fixture.Provider.Calls);
        Assert.False(api.IsRunning);
        Assert.Null(api.Address);

        var address = await api.StartAsync(Token);
        var completion = api.Completion;
        Assert.False(completion.IsCompleted);
        Assert.True(api.IsRunning);
        Assert.Equal(address, api.Address);
        Assert.Equal("http", address.Scheme);
        Assert.Equal("127.0.0.1", address.Host);
        Assert.InRange(address.Port, 1, 65535);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.StartAsync(Token));
        Assert.Throws<InvalidOperationException>(() => api.Delete("review"));
        Assert.Throws<InvalidOperationException>(() => api.SetEnabled("review", false));
        Assert.Throws<InvalidOperationException>(() => api.Save(Settings));
        Assert.Throws<InvalidOperationException>(() => api.Reload());
        Assert.Throws<InvalidOperationException>(() => fixture.Host.ConfigureTemporary(fixture.Host.Settings with { Model = "other" }));
        Assert.Throws<InvalidOperationException>(() => fixture.Host.Configure(fixture.Host.Settings with { BaseUrl = "http://localhost:8321" }));
        Assert.Throws<InvalidOperationException>(() => fixture.Host.ConfigureTemporary(fixture.Host.Settings, "override"));
        fixture.Host.RememberSession(null);
        Assert.Equal("fixture", fixture.Host.Settings.Model);

        using var client = Client(address);
        using var noKey = Client(address, null);
        using var routeKey = Client(address, WebhookFixture.Secret);
        using var health = await noKey.GetAsync("/health", Token);
        using var anonymous = await noKey.GetAsync("/api/sessions", Token);
        using var wrong = await routeKey.GetAsync("/v1/models", Token);
        using var privatePeer = await client.GetAsync("/a2a", Token);
        Assert.Equal(OK, health.StatusCode);
        Assert.Equal(Unauthorized, anonymous.StatusCode);
        Assert.Equal(Unauthorized, wrong.StatusCode);
        Assert.Equal(NotFound, privatePeer.StatusCode);
        var caps = await client.GetFromJsonAsync<JsonElement>("/v1/capabilities", Token);
        Assert.True(caps.GetProperty("features").GetProperty("signed_webhooks").GetBoolean());
        Assert.False(caps.GetProperty("features").GetProperty("external_tools").GetBoolean());
        Assert.Empty(fixture.Provider.Calls);

        await Task.WhenAll(api.StopAsync(), api.StopAsync()).WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.True(completion.IsCompletedSuccessfully);
        Assert.Null(api.Address);
        Assert.False(api.IsRunning);
        fixture.Host.ConfigureTemporary(fixture.Host.Settings with { Model = "changed" });
        Assert.Equal("changed", fixture.Host.Settings.Model);
        api.SetEnabled("review", false);
        keys.Remove("TEST_HOOK_ENV");
        keys["LOCAL_API_ENV"] = "new-api-key";
        using var restarted = Client(await api.StartAsync(Token), "new-api-key");
        using var old = Client(restarted.BaseAddress!, Key);
        using var oldResponse = await old.GetAsync("/v1/models", Token);
        Assert.Equal(Unauthorized, oldResponse.StatusCode);
        var disabled = await restarted.GetFromJsonAsync<JsonElement>("/v1/capabilities", Token);
        Assert.False(disabled.GetProperty("features").GetProperty("signed_webhooks").GetBoolean());
        await api.StopAsync();
        Assert.Empty(fixture.Provider.Calls);
    }

    [Fact]
    public async Task PreviewMatchesSignedDispatchWithoutLeakingProfileDataAndReplaySurvivesRestart()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        var privateChat = fixture.Host.CreateChat("Personal");
        fixture.Host.Store.Append(privateChat.Id, new("user", "personal-note"));
        await using var api = new DesktopApi(fixture.Host, name => keys.GetValueOrDefault(name));
        var disabled = new WebhookRoute("disabled", "generic", "UNDEFINED_DISABLED_ENV");
        api.Save(Settings with { Routes = [Route, disabled] });
        const string body = """{"type":"ignored","repository":{"name":"Readable {event_type}"}}""";
        var sample = DesktopApi.Preview(Route, body, "push");
        Assert.True(sample.Accepted);
        Assert.Equal("Review push · Readable {event_type}", sample.Prompt);
        Assert.Empty(fixture.Provider.Calls);

        using var client = Client(await api.StartAsync(Token), null);
        await Deliver(client, body, NotFound, Key);
        await Deliver(client, body, NotFound, WebhookFixture.Secret, "disabled");
        var accepted = await Deliver(client, body, Accepted, WebhookFixture.Secret);
        Assert.Equal("accepted", accepted.GetProperty("status").GetString());
        var duplicate = await Deliver(client, body, OK, WebhookFixture.Secret);
        Assert.Equal("duplicate", duplicate.GetProperty("status").GetString());
        using var authorised = Client(client.BaseAddress!);
        for (int attempt = 0; attempt < 200; attempt++)
        {
            var health = await authorised.GetFromJsonAsync<JsonElement>("/health/detailed", Token);
            if (health.GetProperty("active_runs").GetInt32() == 0) break;
            await Task.Delay(20, Token);
        }
        var sent = Assert.Single(fixture.Provider.Calls);
        Assert.Equal(sample.Prompt, sent[^1].Content);
        Assert.DoesNotContain(sent, message => message.Content.Contains("profile-private") ||
            message.Content.Contains("profile-soul-private") || message.Content.Contains("personal-note"));
        Assert.Empty(Assert.Single(fixture.Provider.ToolLists));
        Assert.Equal("fixture", Assert.Single(fixture.Models));
        var sessions = await authorised.GetFromJsonAsync<JsonElement>("/api/sessions", Token);
        Assert.DoesNotContain(privateChat.Id, sessions.GetRawText());
        await api.StopAsync();

        using var restarted = Client(await api.StartAsync(Token), null);
        var replay = await Deliver(restarted, body, OK, WebhookFixture.Secret);
        Assert.Equal("duplicate", replay.GetProperty("status").GetString());
        Assert.Single(fixture.Provider.Calls);
    }

    [Fact]
    public async Task DisabledRoutesDoNotResolveSecretsOrChangeRunningSettings()
    {
        await using var fixture = new ApiFixture();
        var requested = new List<string>();
        await using var api = new DesktopApi(fixture.Host, variable =>
        {
            requested.Add(variable);
            return variable == "LOCAL_API_ENV" ? Key : null;
        });
        api.Save(Settings with { Routes = [Route with { Enabled = false }] });
        Assert.Empty(requested);
        api.Validate(api.Settings, checkEnvironment: true);
        Assert.Equal(["LOCAL_API_ENV"], requested);
        await api.StartAsync(Token);
        Assert.Equal(["LOCAL_API_ENV", "LOCAL_API_ENV"], requested);
        await api.StopAsync();
        api.SetEnabled("review", true);
        var failure = await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(Token));
        Assert.Contains("TEST_HOOK_ENV", failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.False(api.IsRunning);
        Assert.Null(api.Address);
        Assert.Empty(fixture.Provider.Calls);
    }

    [Fact]
    public async Task OccupiedPortDoesNotLeakALeaseOrPreventRetry()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var api = new DesktopApi(fixture.Host, name => keys.GetValueOrDefault(name));
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        api.Save(Settings with { Port = port });
        await Assert.ThrowsAnyAsync<IOException>(() => api.StartAsync(Token));
        Assert.Null(api.Address);
        Assert.False(api.IsRunning);
        Assert.True(api.Completion.IsFaulted);
        await api.StopAsync();
        fixture.Host.ConfigureTemporary(fixture.Host.Settings with { Model = "retry" });
        occupied.Stop();
        api.Save(Settings);
        var address = await api.StartAsync(Token);
        Assert.True(address.IsLoopback);
        Assert.True(api.IsRunning);
    }

    [Fact]
    public async Task OnlyOneEditorCanServeEachProfileAndStaleSnapshotsCannotActivate()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var first = new DesktopApi(fixture.Host, name => keys.GetValueOrDefault(name));
        await using var second = new DesktopApi(fixture.Host, name => keys.GetValueOrDefault(name));
        first.Save(Settings);
        Assert.True(second.Settings.Routes[0].Enabled);
        await first.StartAsync(Token);
        await Assert.ThrowsAsync<IOException>(() => second.StartAsync(Token));
        Assert.Throws<IOException>(() => second.SetEnabled("review", false));
        Assert.True(first.IsRunning);
        await first.StopAsync();
        first.SetEnabled("review", false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.StartAsync(Token));
        Assert.False(second.IsRunning);
        Assert.False(second.Reload().Routes[0].Enabled);
        await second.StartAsync(Token);
        Assert.True(second.IsRunning);
    }

    [Fact]
    public async Task DesktopApiRejectsFallbackCredentialAliasesIncludingDecodedWebhookKeys()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var api = new DesktopApi(fixture.Host, variable => keys.GetValueOrDefault(variable));
        api.Save(Settings);
        api.Update(Route with { Signature = "standard" });
        keys["TEST_HOOK_ENV"] = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(WebhookFixture.Secret));
        var alternate = new Application.FallbackEndpoint(Runtime.ProviderKind.Responses,
            "https://standby.example/v1", "review", "LOCAL_API_ENV");
        var settings = fixture.Host.Settings;
        fixture.Host.ConfigureTemporary(settings with { Fallbacks = new(alternate) });
        await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(Token));
        var variable = "STANDBY_" + Guid.NewGuid().ToString("N");
        try
        {
            fixture.Host.ConfigureTemporary(settings with { Fallbacks = new(alternate with { KeyVariable = variable }) });
            foreach (var secret in new[] { Key, WebhookFixture.Secret })
            {
                Environment.SetEnvironmentVariable(variable, secret);
                var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => api.StartAsync(Token));
                Assert.DoesNotContain(secret, blocked.ToString());
                Assert.False(api.IsRunning);
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
        Assert.Empty(fixture.Provider.Calls);
    }

    [Fact]
    public async Task ApiBearerAndRouteCredentialsCannotAliasOrUseProviderCredentials()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var api = new DesktopApi(fixture.Host, variable => keys.GetValueOrDefault(variable));
        api.Save(Settings);
        keys["TEST_HOOK_ENV"] = Key;
        await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(Token));
        Assert.False(api.IsRunning);
        keys["TEST_HOOK_ENV"] = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key));
        api.Update(Route with { Signature = "standard" });
        await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(Token));
        Assert.False(api.IsRunning);
        keys["TEST_HOOK_ENV"] = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(WebhookFixture.Secret));

        var settings = fixture.Host.Settings;
        fixture.Host.ConfigureTemporary(settings, WebhookFixture.Secret);
        var alias = await Assert.ThrowsAsync<InvalidOperationException>(() => api.StartAsync(Token));
        Assert.DoesNotContain(WebhookFixture.Secret, alias.ToString());
        Assert.DoesNotContain(keys["TEST_HOOK_ENV"], alias.ToString());
        fixture.Host.ConfigureTemporary(settings, Key);
        var duplicate = Assert.Throws<InvalidOperationException>(() => api.Validate(api.Settings, checkEnvironment: true));
        Assert.DoesNotContain(Key, duplicate.ToString());
        fixture.Host.ConfigureTemporary(settings with { KeyVariable = "local_api_env" }, "provider-value");
        Assert.Throws<ArgumentException>(() => api.Save(Settings));
        fixture.Host.ConfigureTemporary(settings with { KeyVariable = "TEST_HOOK_ENV" }, "provider-value");
        await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(Token));
        fixture.Host.ConfigureTemporary(settings, "distinct-temporary-provider-key");
        api.Validate(api.Settings, checkEnvironment: true);
        await api.StartAsync(Token);
        Assert.True(api.IsRunning);
        Assert.Empty(fixture.Provider.Calls);
    }

    [Fact]
    public async Task FailedProviderOrApiValidationDoesNotStartJobsOrBindAPort()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var api = new DesktopApi(fixture.Host, variable => keys.GetValueOrDefault(variable));
        api.Save(Settings);
        fixture.Host.ConfigureTemporary(fixture.Host.Settings with { Model = "" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.StartAsync(Token));
        fixture.Host.ConfigureTemporary(fixture.Host.Settings with { Model = "configured" });
        foreach (string value in new[] { "", "sp ace", "comma,token", "line\nbreak" })
        {
            keys["LOCAL_API_ENV"] = value;
            var failure = await Assert.ThrowsAsync<ArgumentException>(() => api.StartAsync(Token));
            Assert.Contains("LOCAL_API_ENV", failure.Message);
            Assert.False(api.IsRunning);
            Assert.Null(api.Address);
        }
        Assert.False(File.Exists(Path.Join(fixture.Host.Profile.Home, "api-routines.db")));
        Assert.Empty(fixture.Provider.Calls);
    }

    [Fact]
    public async Task CancellingTheListenerLifetimeCancelsActiveTurnsAndAllowsRestart()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var api = new DesktopApi(fixture.Host, name => keys.GetValueOrDefault(name));
        api.Save(Settings with { Routes = [Route with { Prompt = "hold" }] });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var client = Client(await api.StartAsync(lifetime.Token), null);
        var running = api.Completion;
        await Deliver(client, WebhookFixture.DefaultBody, Accepted, WebhookFixture.Secret);
        await fixture.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await lifetime.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(30), Token);
        await fixture.Provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.False(api.IsRunning);
        Assert.Null(api.Address);
        Assert.Single(fixture.Provider.Calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.StartAsync(lifetime.Token));
        Assert.False(api.IsRunning);
        await api.StartAsync(Token);
        Assert.True(api.IsRunning);
        Assert.Single(fixture.Provider.Calls);
    }

    [Fact]
    public async Task StopDuringStartupCannotStrandAListenerOrItsSettingsPin()
    {
        await using var fixture = new ApiFixture();
        var keys = Keys();
        await using var api = new DesktopApi(fixture.Host, name => keys.GetValueOrDefault(name));
        api.Save(Settings);
        var start = api.StartAsync(Token);
        await api.StopAsync().WaitAsync(TimeSpan.FromSeconds(30), Token);
        try { await start.WaitAsync(TimeSpan.FromSeconds(15), Token); }
        catch (OperationCanceledException) when (!Token.IsCancellationRequested) { }
        Assert.False(api.IsRunning);
        Assert.Null(api.Address);
        fixture.Host.ConfigureTemporary(fixture.Host.Settings with { Model = "retry" });
        await api.StartAsync(Token);
        await api.DisposeAsync();
        await api.DisposeAsync();
        Assert.True(api.Completion.IsCompletedSuccessfully);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => api.StartAsync(Token));
        Assert.Throws<ObjectDisposedException>(() => api.Save(Settings));
        fixture.Host.ConfigureTemporary(fixture.Host.Settings with { Model = "host-still-available" });
        Assert.Empty(fixture.Provider.Calls);
    }
}
