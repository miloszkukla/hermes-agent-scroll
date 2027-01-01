using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hermes.A2A;
using Hermes.Core;

namespace Hermes.Server.Tests;

public sealed partial class A2aRouteTests : IAsyncDisposable
{
    const string Alice = "synthetic-alice-credential-123456";
    const string Bob = "synthetic-bob-credential-123456";
    readonly string _aliceName = "A2A_ALICE_" + Guid.NewGuid().ToString("N");
    readonly string _bobName = "A2A_BOB_" + Guid.NewGuid().ToString("N");
    readonly ApiFixture _api = new();
    static CancellationToken Token => ApiFixture.Token;
    string Config => Path.Combine(_api.Host.Profile.Home, "peers.json");

    public A2aRouteTests()
    {
        Environment.SetEnvironmentVariable(_aliceName, Alice);
        Environment.SetEnvironmentVariable(_bobName, Bob);
        File.WriteAllText(Config, JsonSerializer.Serialize(new
        {
            name = "Test operator", callers = new[]
            {
                new { name = "alice", tokenVariable = _aliceName }, new { name = "bob", tokenVariable = _bobName }
            }
        }));
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable(_aliceName, null);
        Environment.SetEnvironmentVariable(_bobName, null);
        await _api.DisposeAsync();
    }

    static object Message(string id, string text, string? context = "shared") =>
        new { message = new { messageId = id, contextId = context, role = "ROLE_USER", parts = new[] { new { text } } } };

    async Task<JsonElement> Rpc(string caller, string method, object args)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/a2a");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller);
        request.Content = JsonContent.Create(new { jsonrpc = "2.0", method, id = 42, @params = args });
        using var response = await _api.Client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(42, result.GetProperty("id").GetInt32());
        Assert.Equal("2.0", result.GetProperty("jsonrpc").GetString());
        return result;
    }

    [Fact]
    public async Task ServerRefusesReusedProviderOrWebhookSecretsEvenViaDifferentVariables()
    {
        var alias = "A2A_ALIAS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(alias, Alice);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var hooks = Path.Combine(_api.Host.Profile.Home, "hooks.json");
            File.WriteAllText(hooks, JsonSerializer.Serialize(new
            {
                routes = new { build = new { signature = "github", secretEnv = alias } }
            }));
            var webhook = await Assert.ThrowsAsync<ArgumentException>(() => HermesApi.RunCoreAsync(
                _api.Host, ApiFixture.Key, 0, timeout.Token, webhookConfig: hooks, a2aConfig: Config));
            Assert.Contains("A2A callers", webhook.Message);
            Assert.DoesNotContain(Alice, webhook.Message);
            _api.Host.Configure(_api.Host.Settings with { KeyVariable = alias });
            var provider = await Assert.ThrowsAsync<ArgumentException>(() => HermesApi.RunCoreAsync(
                _api.Host, ApiFixture.Key, 0, timeout.Token, a2aConfig: Config));
            Assert.Contains("A2A callers", provider.Message);
            Assert.DoesNotContain(Alice, provider.Message);
            Assert.Empty(_api.Provider.Calls);
        }
        finally { Environment.SetEnvironmentVariable(alias, null); }
    }

    [Fact]
    public async Task PeerSurfaceDefaultsOffAndHasDedicatedCredentialsEvenForDiscovery()
    {
        await _api.StartAsync();
        using (var absent = await _api.Client.GetAsync("/.well-known/agent-card.json", Token))
            Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        await _api.StopAsync();
        await _api.StartAsync(a2aConfig: Config);
        using (var apiKey = await _api.Client.GetAsync("/.well-known/agent-card.json", Token))
            Assert.Equal(HttpStatusCode.Unauthorized, apiKey.StatusCode);
        _api.Client.DefaultRequestHeaders.Authorization = new("Bearer", Alice);
        foreach (var route in new[] { "/.well-known/agent-card.json", "/.well-known/agent.json", "/a2a/.well-known/agent-card.json" })
        {
            var card = await _api.Client.GetFromJsonAsync<JsonElement>(route, Token);
            Assert.Equal("Test operator", card.GetProperty("name").GetString());
            Assert.Equal(new Uri(_api.Client.BaseAddress!, "a2a").AbsoluteUri,
                card.GetProperty("supportedInterfaces")[0].GetProperty("url").GetString());
            Assert.False(card.GetProperty("capabilities").GetProperty("pushNotifications").GetBoolean());
            Assert.DoesNotContain(Alice, card.ToString());
        }
        using var forbidden = await _api.Client.GetAsync("/api/sessions", Token);
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);
        using var privateGrant = await _api.Client.PostAsync("/api/gateway/attach", null, Token);
        Assert.Equal(HttpStatusCode.Unauthorized, privateGrant.StatusCode);
        Assert.Empty(_api.Provider.Calls);
    }

    [Fact]
    public async Task NamedCallersCannotReadCancelOrContinueOneAnothersNativeOrPeerConversations()
    {
        await _api.StartAsync(a2aConfig: Config);
        var existing = await _api.NewSessionAsync("private native title");
        var args = Message("same-id", "/inspect @SOUL.md alice-private " + Alice, existing);
        var first = (await Rpc(Alice, "SendMessage", args)).GetProperty("result").GetProperty("task");
        var id = first.GetProperty("id").GetString();
        Assert.Equal("TASK_STATE_COMPLETED", first.GetProperty("status").GetProperty("state").GetString());
        Assert.DoesNotContain(Alice, first.ToString());
        Assert.DoesNotContain("private reasoning", first.ToString());
        Assert.Equal(id, (await Rpc(Alice, "message/send", args)).GetProperty("result").GetProperty("id").GetString());
        Assert.Equal(-32602, (await Rpc(Alice, "SendMessage", Message("same-id", "changed", existing)))
            .GetProperty("error").GetProperty("code").GetInt32());
        foreach (var method in new[] { "GetTask", "tasks/get", "CancelTask", "SubscribeToTask" })
            Assert.Equal(-32001, (await Rpc(Bob, method, new { id })).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, (await Rpc(Bob, "tasks/list", new { })).GetProperty("result").GetProperty("totalSize").GetInt32());
        await Rpc(Bob, "SendMessage", Message("same-id", "bob-private", existing));
        await Rpc(Alice, "SendMessage", Message("next-id", "continue", existing));
        var calls = _api.Provider.Calls.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.All(_api.Provider.ToolLists, tools => Assert.Empty(tools));
        Assert.Contains("/inspect @SOUL.md", Assert.Single(calls[0]).Content);
        Assert.Contains("bob-private", Assert.Single(calls[1]).Content);
        Assert.Equal(["user", "assistant", "user"], calls[2].Select(m => m.Role));
        Assert.DoesNotContain("bob-private", JsonSerializer.Serialize(calls[2]));
        var all = JsonSerializer.Serialize(calls);
        foreach (var text in new[] { "private native title", "profile-soul-private", "profile-private", Alice })
            Assert.DoesNotContain(text, all);
        var native = await _api.SendAsync(HttpMethod.Get, "/api/sessions");
        Assert.DoesNotContain("alice-private", native.ToString());
        Assert.DoesNotContain("bob-private", native.ToString());
    }

    [Fact]
    public async Task RepeatedMessageAfterRestartUsesTheOriginalRecordedTaskAndModelChangesPartitionHistory()
    {
        await _api.StartAsync(a2aConfig: Config);
        var request = Message("retry-key", "original");
        var task = (await Rpc(Alice, "SendMessage", request)).GetProperty("result").GetProperty("task");
        var id = task.GetProperty("id").GetString();
        await _api.StopAsync();
        await _api.StartAsync(a2aConfig: Config);
        Assert.Equal(id, (await Rpc(Alice, "message/send", request)).GetProperty("result").GetProperty("id").GetString());
        Assert.Single(_api.Provider.Calls);
        await _api.StopAsync();
        _api.Host.Configure(_api.Host.Settings with { Model = "other" });
        await _api.StartAsync(a2aConfig: Config);
        Assert.Equal(-32001, (await Rpc(Alice, "GetTask", new { id })).GetProperty("error").GetProperty("code").GetInt32());
        await Rpc(Alice, "SendMessage", Message("new", "fresh"));
        Assert.Single(_api.Provider.Calls.Last());
    }

    [Fact]
    public async Task StreamingUsesJsonRpcEnvelopesAndReturnsTheCompletedArtifact()
    {
        await _api.StartAsync(a2aConfig: Config);
        _api.Client.DefaultRequestHeaders.Authorization = new("Bearer", Alice);
        using var response = await _api.Client.PostAsJsonAsync("a2a",
            new { jsonrpc = "2.0", method = "SendStreamingMessage", id = "stream", @params = Message("stream", "blue") }, Token);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        var stream = await response.Content.ReadAsStringAsync(Token);
        var frames = stream.Split("\n\n").Where(s => s.StartsWith("data: ", StringComparison.Ordinal))
            .Select(s => JsonSerializer.Deserialize<JsonElement>(s[6..])).ToArray();
        Assert.All(frames, f => Assert.Equal("stream", f.GetProperty("id").GetString()));
        Assert.Equal("TASK_STATE_WORKING", frames[0].GetProperty("result").GetProperty("task").GetProperty("status").GetProperty("state").GetString());
        Assert.Contains("blue", frames[1].GetProperty("result").GetProperty("artifactUpdate").ToString());
        Assert.Equal("TASK_STATE_COMPLETED", frames[2].GetProperty("result").GetProperty("statusUpdate").GetProperty("status").GetProperty("state").GetString());
        Assert.EndsWith(": done\n\n", stream);
    }

    [Fact]
    public async Task ApprovedNativePeerToolCallsUseTheSameServerContract()
    {
        await _api.StartAsync(a2aConfig: Config);
        var local = Directory.CreateDirectory(Path.Combine(_api.Host.Profile.Home, "outbound-fixture"));
        var url = new Uri(_api.Client.BaseAddress!, "a2a").AbsoluteUri;
        await File.WriteAllTextAsync(Path.Combine(local.FullName, "a2a.json"),
            JsonSerializer.Serialize(new { peers = new[] { new { name = "researcher", url, tokenVariable = _aliceName } } }), Token);
        using var tools = A2aTools.Open(local.FullName, "operator-session", (_, _) => Task.FromResult(true));
        var discovery = await tools.ExecuteAsync(new ToolCall("1", "a2a_discover", """{"agent":"researcher"}"""), Token);
        Assert.False(discovery.IsError, discovery.Content);
        Assert.Contains("Test operator", discovery.Content);
        var call = await tools.ExecuteAsync(new ToolCall("2", "a2a_call", """{"agent":"researcher","message":"hello-world"}"""), Token);
        Assert.False(call.IsError, call.Content);
        Assert.Contains("hello-world", call.Content);
        Assert.Contains("TASK_STATE_COMPLETED", call.Content);
        Assert.Single(_api.Provider.Calls);
    }

    [Fact]
    public async Task CallerCanSubscribeAndCancelAfterAnImmediateReturnAndCancellationStopsTheProvider()
    {
        _api.Provider.PauseWhen = text => text.Contains("pause-here", StringComparison.Ordinal);
        await _api.StartAsync(a2aConfig: Config);
        var args = new
        {
            configuration = new { returnImmediately = true },
            message = new { messageId = "pending", role = "ROLE_USER", parts = new[] { new { text = "pause-here" } } }
        };
        var task = (await Rpc(Alice, "SendMessage", args)).GetProperty("result").GetProperty("task");
        var id = task.GetProperty("id").GetString();
        Assert.Equal("TASK_STATE_WORKING", task.GetProperty("status").GetProperty("state").GetString());
        await _api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/a2a");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Alice);
        request.Content = JsonContent.Create(new { jsonrpc = "2.0", method = "tasks/subscribe", id = 2, @params = new { id } });
        using var subscription = await _api.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
        Assert.Equal("text/event-stream", subscription.Content.Headers.ContentType!.MediaType);
        Assert.Equal(-32001, (await Rpc(Bob, "CancelTask", new { id })).GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(_api.Provider.Cancelled.Task.IsCompleted);
        var canceled = (await Rpc(Alice, "tasks/cancel", new { taskId = id })).GetProperty("result");
        Assert.Equal("TASK_STATE_CANCELED", canceled.GetProperty("status").GetProperty("state").GetString());
        await _api.Provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var events = await subscription.Content.ReadAsStringAsync(Token);
        Assert.Contains("TASK_STATE_WORKING", events);
        Assert.Contains("TASK_STATE_CANCELED", events);
        Assert.DoesNotContain("artifactUpdate", events);
        Assert.Equal(-32002, (await Rpc(Alice, "CancelTask", new { id })).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Single(_api.Provider.Calls);
    }

    [Fact]
    public async Task MalformedPayloadsAndUnsupportedDelegationNeverDispatch()
    {
        await _api.StartAsync(a2aConfig: Config);
        var message = new { messageId = "msg", role = "ROLE_USER", parts = new[] { new { text = "no" } } };
        object[] invalid =
        [
            new { message, profile = "default" }, new { message, tenant = "another" },
            new { message, peer = "bob" }, new { message, contextId = "../other" },
            new { message, configuration = new { taskPushNotificationConfig = new { url = "http://127.0.0.1:9" } } },
            new { message = new { messageId = "msg", role = "ROLE_AGENT", parts = new[] { new { text = "no" } } } },
            new { message = new { messageId = "msg", role = "ROLE_USER", parts = new[] { new { url = "file:///test" } } } }
        ];
        foreach (var args in invalid)
            Assert.Equal(-32602, (await Rpc(Alice, "SendMessage", args)).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32601, (await Rpc(Alice, "CreateTaskPushNotificationConfig", new { }))
            .GetProperty("error").GetProperty("code").GetInt32());
        _api.Client.DefaultRequestHeaders.Authorization = new("Bearer", Alice);
        using var excessive = await _api.Client.PostAsJsonAsync("a2a", new { input = new string('x', 66000) }, Token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, excessive.StatusCode);
        Assert.Empty(_api.Provider.Calls);
    }

    [Theory]
    [InlineData(false, 65536, HttpStatusCode.OK)]
    [InlineData(true, 65536, HttpStatusCode.OK)]
    [InlineData(false, 65537, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(true, 65537, HttpStatusCode.RequestEntityTooLarge)]
    public async Task PeerLimitCountsBytesForBothStreamingAndFixedLengthRequests(bool stream, int length, HttpStatusCode expected)
    {
        await _api.StartAsync(a2aConfig: Config);
        _api.Client.DefaultRequestHeaders.Authorization = new("Bearer", Alice);
        var value = new { x = new string('a', length - 8) };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        Assert.Equal(length, bytes.Length);
        using HttpContent content = stream ? JsonContent.Create(value) : new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        using var result = await _api.Client.PostAsync("a2a", content, Token);
        Assert.Equal(expected, result.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            using var body = JsonDocument.Parse(await result.Content.ReadAsStringAsync(Token));
            Assert.Equal(-32600, body.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        Assert.Empty(_api.Provider.Calls);
    }

    [Theory]
    [InlineData("Origin")]
    [InlineData("X-Forwarded-Host")]
    [InlineData("Sec-Fetch-Site")]
    public async Task BrowserAndForwardedTrafficAreRejected(string name)
    {
        await _api.StartAsync(a2aConfig: Config);
        _api.Client.DefaultRequestHeaders.Authorization = new("Bearer", Alice);
        _api.Client.DefaultRequestHeaders.Add(name, name == "Origin" ? _api.Client.BaseAddress!.GetLeftPart(UriPartial.Authority) : "external");
        using var response = await _api.Client.GetAsync("/.well-known/agent.json", Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
