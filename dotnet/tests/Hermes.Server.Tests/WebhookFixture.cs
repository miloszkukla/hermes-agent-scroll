using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

internal sealed class WebhookFixture : IAsyncDisposable
{
    internal const string Secret = "webhook-loopback-fixture-secret";
    internal const string DefaultBody = """{"type":"push","message":"review"}""";
    internal ApiFixture Api { get; } = new();
    private HttpClient _sender = null!;
    private string _scheme = "generic";
    private string _route = "build";
    private readonly string _variable = "HERMES_HOOK_TEST_" + Guid.NewGuid().ToString("N");

    internal async Task StartAsync(string signature = "generic", string prompt = "{message}", string[]? events = null,
        int rateLimit = 30, int maxBodyBytes = 1_048_576, int timeoutSeconds = 60,
        string route = "build", bool workspace = false, bool enabled = true)
    {
        _route = route;
        _scheme = signature;
        var definition = new { signature, prompt, events, rateLimit, maxBodyBytes, timeoutSeconds, secretEnv = _variable };
        string path = Path.Combine(Api.Host.Profile.Root, "hooks.json");
        var project = workspace ? Directory.CreateDirectory(Path.Combine(Api.Host.Profile.Root, "workspace")) : null;
        File.WriteAllText(path, JsonSerializer.Serialize(new { routes = new Dictionary<string, object> { [route] = definition } }));
        try
        {
            var value = signature is "svix" or "standard"
                ? "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret)) : Secret;
            Environment.SetEnvironmentVariable(_variable, value);
            await Api.StartAsync(enabled ? path : null, project?.FullName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(_variable, null);
        }
        _sender?.Dispose();
        _sender = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = Api.Client.BaseAddress,
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    internal async Task<JsonElement> SendAsync(HttpStatusCode? expected, string body = DefaultBody,
        string? scheme = null, long? timestamp = null, string? path = null, string id = "signed-id-1",
        string contentType = "application/json", Action<HttpRequestMessage>? change = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path ?? "/webhooks/" + _route);
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        var stamp = (timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(CultureInfo.InvariantCulture);
        var family = scheme ?? _scheme;
        static byte[] Mac(string content) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(content));
        static string Sign(string content) => Convert.ToHexStringLower(Mac(content));
        switch (family)
        {
            case "generic":
                request.Headers.Add("X-Webhook-Timestamp", stamp);
                request.Headers.Add("X-Webhook-Signature-V2", Sign(stamp + "." + body));
                break;
            case "github":
                request.Headers.Add("X-Hub-Signature-256", "sha256=" + Sign(body));
                request.Headers.Add("X-GitHub-Delivery", id);
                request.Headers.Add("X-GitHub-Event", "push");
                break;
            case "gitlab":
                request.Headers.Add("X-Gitlab-Token", Secret);
                request.Headers.Add("X-GitLab-Event", "push");
                break;
            case "linear":
                request.Headers.Add("Linear-Signature", Sign(body));
                break;
            case "standard":
            case "svix":
                var prefix = family == "svix" ? "svix" : "webhook";
                request.Headers.Add(prefix + "-id", id);
                request.Headers.Add(prefix + "-timestamp", stamp);
                var signed = Convert.ToBase64String(Mac($"{id}.{stamp}.{body}"));
                request.Headers.Add(prefix + "-signature", "v1,old-signature v1," + signed);
                break;
            case "legacy":
                request.Headers.Add("X-Webhook-Signature", Sign(body));
                break;
            case "none":
                break;
            default:
                throw new ArgumentException("Unknown test signature family.");
        }
        change?.Invoke(request);
        using var response = await _sender.SendAsync(request, Token);
        if (expected != null) Assert.Equal(expected, response.StatusCode);
        else Assert.True(response.IsSuccessStatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    internal async Task IdleAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while ((await Api.SendAsync(HttpMethod.Get, "/health/detailed")).GetProperty("active_runs").GetInt32() != 0)
            await Task.Delay(20, deadline.Token);
    }

    public async ValueTask DisposeAsync()
    {
        _sender?.Dispose();
        await Api.DisposeAsync();
    }
}
