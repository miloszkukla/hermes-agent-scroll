using System.Net;
using System.Text.Json;
using static Hermes.Messaging.Tests.BridgeFixtures;

namespace Hermes.Messaging.Tests;

public sealed class SignalTests
{
    private static HttpResponseMessage Reply(Request request) =>
        Json(new { jsonrpc = "2.0", id = request.Body.Text("id"), result = new { timestamp = 1500, results = new[] { new { type = "SUCCESS" } } } });

    [Fact]
    public async Task Original_SSE_reconnect_fixture_resumes_only_after_completed_data_then_routes_to_the_same_DM()
    {
        var streams = Sample("SignalEvents");
        int connection = 0;
        using var transport = new Transport(request => request.Url.AbsolutePath switch
        {
            "/api/v1/check" => new(HttpStatusCode.OK),
            "/api/v1/events" => Events(streams[connection++].GetString()!),
            "/api/v1/rpc" => Reply(request),
            _ => throw new InvalidOperationException()
        });
        using var client = new HttpClient(transport);
        var bot = new SignalAdapter(Settings(SignalEnv()), client);
        await bot.IdentifyAsync(Token);
        var inputs = new List<IncomingMessage>();
        await bot.ListenAsync(inputs.Add, Token);
        await bot.ListenAsync(inputs.Add, Token);
        Assert.Equal(["m1", "m2"], inputs.Select(m => m.Text));
        Assert.Equal(inputs[0].ScopeId, inputs[1].ScopeId);
        Assert.NotEqual(inputs[0].Receipt, inputs[1].Receipt);
        Assert.True(inputs[0].Direct);
        Assert.Equal(Sender, inputs[0].SenderId);
        Assert.Null(transport.Requests[1].LastEventId);
        Assert.Equal("1", transport.Requests[2].LastEventId);
        Assert.Equal("text/event-stream", transport.Requests[1].Accept);
        Assert.Equal("http://127.0.0.1:8080/api/v1/events?account=%2B15551234567", transport.Requests[1].Url.AbsoluteUri);

        await bot.SendAsync(inputs[1], "response", Token);
        var rpc = transport.Requests.Last();
        Assert.Equal(HttpMethod.Post, rpc.Method);
        Assert.Equal("2.0", rpc.Body.Text("jsonrpc"));
        Assert.Equal("send", rpc.Body.Text("method"));
        var data = rpc.Body.Field("params");
        Assert.Equal(Account, data.Text("account"));
        Assert.Equal("response", data.Text("message"));
        Assert.Equal(Sender, Assert.Single(data.Field("recipient").EnumerateArray()).GetString());
        Assert.Null(data.Text("groupId"));
        Assert.All(transport.Requests, r => Assert.Null(r.Authorization));
    }

    [Fact]
    public async Task A_failed_admission_does_not_consume_the_stream_id()
    {
        string stream = Sample("SignalEvents")[0].GetString()!;
        using var transport = new Transport(request => request.Url.AbsolutePath.EndsWith("check", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) : Events(stream));
        using var client = new HttpClient(transport);
        var bot = new SignalAdapter(Settings(SignalEnv()), client);
        await bot.IdentifyAsync(Token);
        await Assert.ThrowsAsync<IOException>(() => bot.ListenAsync(_ => throw new IOException(), Token));
        var events = new List<IncomingMessage>();
        await bot.ListenAsync(events.Add, Token);
        Assert.Single(events);
        Assert.Null(transport.Requests.Last().LastEventId);
    }

    [Fact]
    public async Task Signal_groups_require_a_listed_sender_listed_group_and_exact_bot_mention()
    {
        string Data(string body, string sender = Sender, string group = "abc123==", string? mention = null, long timestamp = 1) =>
            "data: " + JsonSerializer.Serialize(new
            {
                account = Account,
                envelope = new
                {
                    sourceNumber = sender, sourceUuid = SenderUuid, timestamp,
                    dataMessage = new
                    {
                        message = body, groupInfo = new { groupId = group, type = "DELIVER" },
                        mentions = mention == null ? null : new[] { new { uuid = mention, start = 0, length = 1 } }
                    }
                }
            }) + "\r\n\r\n";
        string stream = ": keepalive\n\n" + Data("ambient speech") + Data("x@" + Account + " ignored") +
            Data("@" + Account + "0 ignored") + Data("@" + Account + " foreign", group: "other") +
            Data("@" + Account + " denied", sender: "+15551112222") + Data("@" + Account + " own", sender: Account) +
            Data("@" + Account + " direct mention") + Data("\uFFFC structured mention", mention: OwnUuid, timestamp: 2);
        using var transport = new Transport(request => request.Url.AbsolutePath switch
        {
            "/api/v1/check" => new(HttpStatusCode.OK),
            "/api/v1/events" => Events(stream),
            _ => Reply(request)
        });
        using var client = new HttpClient(transport);
        var bot = new SignalAdapter(Settings(SignalEnv()), client);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        await bot.ListenAsync(events.Add, Token);
        Assert.Equal(["direct mention", "structured mention"], events.Select(e => e.Text));
        Assert.All(events, e =>
        {
            Assert.Equal("group:abc123==", e.ChatId);
            Assert.False(e.Direct);
            Assert.True(e.Mentioned);
        });
        await bot.SendAsync(events[0], "answer", Token);
        var parameters = transport.Requests.Last().Body.Field("params");
        Assert.Equal("abc123==", parameters.Text("groupId"));
        Assert.Equal(JsonValueKind.Undefined, parameters.Field("recipient").ValueKind);
    }

    [Fact]
    public async Task UUID_access_ignores_sync_echoes_wrong_accounts_stories_and_malformed_envelopes()
    {
        var env = SignalEnv();
        env["SIGNAL_ALLOWED_USERS"] = SenderUuid;
        string stream = """
            data: not-json
            data: {"envelope":{"timestamp":2,"sourceUuid":"aaaaaaaa-0000-0000-0000-000000000001","syncMessage":{"sentMessage":{"message":"echo"}}}}
            data: {"account":"+15550000009","envelope":{"timestamp":3,"sourceUuid":"aaaaaaaa-0000-0000-0000-000000000001","dataMessage":{"message":"other account"}}}
            data: {"timestamp":4,"sourceUuid":"aaaaaaaa-0000-0000-0000-000000000001","storyMessage":{},"dataMessage":{"message":"story"}}
            data: {"timestamp":5,"sourceUuid":"aaaaaaaa-0000-0000-0000-000000000001","dataMessage":{"message":"invalid group","groupInfo":{}}}
            data: {"timestamp":6,"sourceUuid":"aaaaaaaa-0000-0000-0000-000000000001","dataMessage":{"message":"   "}}
            data: {"timestamp":7,"sourceUuid":"aaaaaaaa-0000-0000-0000-000000000001","sourceNumber":"+15550000001","dataMessage":{"message":"accepted"}}

            """;
        using var transport = new Transport(request => request.Url.AbsolutePath switch
        {
            "/api/v1/check" => new(HttpStatusCode.OK),
            "/api/v1/events" => Events(stream),
            _ => Json(new { jsonrpc = "2.0", id = request.Body.Text("id"), error = new { message = "connection detail" } })
        });
        using var client = new HttpClient(transport);
        var bot = new SignalAdapter(Settings(env), client);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        await bot.ListenAsync(events.Add, Token);
        var input = Assert.Single(events);
        Assert.Equal(SenderUuid, input.SenderId);
        Assert.Equal("accepted", input.Text);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => bot.SendAsync(input, "answer", Token));
        Assert.DoesNotContain("connection detail", error.ToString());
    }

    [Fact]
    public async Task Oversized_SSE_lines_and_redirects_do_not_reach_the_agent()
    {
        using var oversized = new Transport(request => request.Url.AbsolutePath.EndsWith("check", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) : Events(new string('a', 1024 * 1024 + 1)));
        using var client = new HttpClient(oversized);
        var bot = new SignalAdapter(Settings(SignalEnv()), client);
        await bot.IdentifyAsync(Token);
        var inputs = new List<IncomingMessage>();
        await Assert.ThrowsAsync<IOException>(() => bot.ListenAsync(inputs.Add, Token));
        Assert.Empty(inputs);
        using var redirect = new HttpClient(new Transport(_ => new(HttpStatusCode.Redirect)));
        var redirected = new SignalAdapter(Settings(SignalEnv()), redirect);
        await Assert.ThrowsAsync<ConfigurationFailure>(() => redirected.IdentifyAsync(Token));
    }
}
