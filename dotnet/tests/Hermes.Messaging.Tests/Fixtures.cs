using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Hermes.Messaging.Tests;

internal sealed record CapturedRequest(string Url, string? Authorization, JsonElement Body, HttpMethod Method);

internal sealed class FixtureHttp(params string[] responses) : HttpMessageHandler
{
    internal List<CapturedRequest> Requests { get; } = [];
    internal Action<int>? Received { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var body = request.Content == null ? default : JsonElement.Parse(await request.Content.ReadAsStringAsync(token));
        Requests.Add(new(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body, request.Method));
        Received?.Invoke(Requests.Count);
        token.ThrowIfCancellationRequested();
        string response = responses[Requests.Count - 1];
        if (response == "unauthorized")
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        if (response == "no-state")
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"errcode":"M_NOT_FOUND"}""") };
        if (response == "not-found")
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (response == "timeout")
            throw new HttpRequestException("sensitive connection information");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
    }
}

internal sealed class FixtureSocket(params string[] events) : WebSocket
{
    private int _next;
    internal List<JsonElement> Sent { get; } = [];
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override WebSocketState State => WebSocketState.Open;
    public override void Abort() { }
    public override void Dispose() { }
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken token) =>
        Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken token) =>
        Task.CompletedTask;

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_next == events.Length)
            return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
        int length = Encoding.UTF8.GetBytes(events[_next++], buffer.AsSpan());
        return Task.FromResult(new WebSocketReceiveResult(length, WebSocketMessageType.Text, true));
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Sent.Add(JsonElement.Parse(buffer.AsSpan()));
        return Task.CompletedTask;
    }
}

internal static class Fixture
{
    internal static AdapterSettings Settings(string platform, string users, string? channels = null)
    {
        string key = platform.ToUpperInvariant();
        var values = new Dictionary<string, string?>
        {
            [key + "_BOT_TOKEN"] = "500:example",
            [key + "_ALLOWED_USERS"] = users,
            [key + "_ALLOWED_CHANNELS"] = channels,
            [key + "_APP_TOKEN"] = "example"
        };
        return Assert.Single(AdapterSettings.Load(name => values.GetValueOrDefault(name)));
    }

    internal const string TelegramIdentity = """{"ok":true,"result":{"id":500,"is_bot":true,"username":"ExampleBot"}}""";
    internal const string DiscordIdentity = """{"id":"500","bot":true}""";
    internal const string SlackIdentity = """{"ok":true,"user_id":"UBOT","team_id":"T123"}""";
    internal const string Success = """{"ok":true,"result":{}}""";
}
