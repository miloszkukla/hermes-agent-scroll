using System.Net;
using System.Text;
using System.Text.Json;

namespace Hermes.Messaging.Tests;

internal static class BridgeFixtures
{
    internal const string Account = "+15551234567";
    internal const string Sender = "+15550000001";
    internal const string SenderUuid = "aaaaaaaa-0000-0000-0000-000000000001";
    internal const string OwnUuid = "bbbbbbbb-0000-0000-0000-000000000002";
    internal const string BridgeSecret = "synthetic-bridge-session-secret-value";
    internal const string WaSender = "15550000001@s.whatsapp.net";
    internal const string WaBot = "15551234567@s.whatsapp.net";
    internal const string WaGroup = "120363333333333@g.us";
    internal static string Session => Path.GetFullPath("fixture-session");
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static Dictionary<string, string?> SignalEnv() => new()
    {
        ["SIGNAL_HTTP_URL"] = "http://localhost:8080",
        ["SIGNAL_ACCOUNT"] = Account,
        ["SIGNAL_ACCOUNT_UUID"] = OwnUuid,
        ["SIGNAL_ALLOWED_USERS"] = Sender,
        ["SIGNAL_GROUP_ALLOWED_USERS"] = "abc123=="
    };

    internal static Dictionary<string, string?> WhatsAppEnv() => new()
    {
        ["WHATSAPP_ENABLED"] = "true",
        ["WHATSAPP_MODE"] = "bot",
        ["WHATSAPP_BRIDGE_URL"] = "http://127.0.0.1:3000/",
        ["WHATSAPP_SESSION_PATH"] = Session,
        ["HERMES_WHATSAPP_BRIDGE_TOKEN"] = BridgeSecret,
        ["WHATSAPP_ALLOWED_USERS"] = "15550000001",
        ["WHATSAPP_GROUP_POLICY"] = "allowlist",
        ["WHATSAPP_GROUP_ALLOWED_USERS"] = WaGroup
    };

    internal static AdapterSettings Settings(Dictionary<string, string?> env) =>
        Assert.Single(AdapterSettings.Load(env.GetValueOrDefault));

    // Captured offline from upstream test_signal_sse_resume._event and the
    // bridge_helpers.js and bridge_auth.js pure functions. No listener needed.
    internal static JsonElement Sample(string name)
    {
        using var stream = typeof(BridgeFixtures).Assembly.GetManifestResourceStream("Hermes.Messaging.Tests.Fixtures." + name + ".json");
        using var document = JsonDocument.Parse(stream!);
        return document.RootElement.Clone();
    }

    internal static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
    };

    internal static HttpResponseMessage Events(string payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload, Encoding.UTF8, "text/event-stream")
    };

    internal sealed record Request(Uri Url, HttpMethod Method, JsonElement Body, string? Authorization,
        string? Challenge, string? LastEventId, string? Accept);

    internal sealed class Transport(Func<Request, HttpResponseMessage> responder) : HttpMessageHandler
    {
        internal List<Request> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string? Header(string key) => request.Headers.TryGetValues(key, out var values) ? values.Single() : null;
            var body = request.Content == null ? default : JsonElement.Parse(await request.Content.ReadAsStringAsync(token));
            var captured = new Request(request.RequestUri!, request.Method, body, Header("Authorization"),
                Header("X-Hermes-Bridge-Challenge"), Header("Last-Event-ID"), Header("Accept"));
            Requests.Add(captured);
            return responder(captured);
        }
    }
}
