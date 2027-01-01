using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Hermes.Messaging.Tests.BridgeFixtures;

namespace Hermes.Messaging.Tests;

public sealed class WhatsAppTests
{
    private static HttpResponseMessage Proof(Request request)
    {
        Assert.Null(request.Authorization);
        Assert.NotEmpty(request.Challenge!);
        string digest = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(BridgeSecret),
            Encoding.UTF8.GetBytes(request.Challenge!)));
        return Json(new { authProof = digest });
    }

    internal static HttpResponseMessage Respond(Request request)
    {
        if (request.Url.AbsolutePath == "/auth-proof")
            return Proof(request);
        Assert.Equal("Bearer " + BridgeSecret, request.Authorization);
        return request.Url.AbsolutePath switch
        {
            "/health" => Json(new { status = "connected", session = Session, healthy = true }),
            "/messages" => Json(Sample("WhatsAppText").Field("events")),
            "/send" => Json(new { success = true, messageId = "sent" }),
            _ => throw new InvalidOperationException()
        };
    }

    [Fact]
    public void Auth_proof_matches_the_upstream_bridge_auth_helper()
    {
        var fixture = Sample("WhatsAppText");
        string nonce = fixture.Text("challenge")!;
        string proof = fixture.Text("proof")!;
        Assert.True(WhatsAppAdapter.ValidProof(BridgeSecret, nonce, proof));
        Assert.False(WhatsAppAdapter.ValidProof(BridgeSecret, nonce + "changed", proof));
        Assert.False(WhatsAppAdapter.ValidProof(BridgeSecret, nonce, "malformed"));
    }

    [Fact]
    public async Task Original_bridge_helper_events_route_DM_and_group_replies_after_listener_verification()
    {
        using var transport = new Transport(Respond);
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(WhatsAppEnv()), client);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        await bot.PollOnceAsync(events.Add, Token);
        Assert.Equal(["hello direct", "hello group"], events.Select(e => e.Text));
        Assert.True(events[0].Direct);
        Assert.Equal(WaSender, events[0].ChatId);
        Assert.Equal(WaGroup, events[1].ChatId);
        Assert.Equal(WaSender, events[1].SenderId);
        Assert.True(events[1].Mentioned);
        Assert.NotEqual(events[0].ScopeId, events[1].ScopeId);
        Assert.DoesNotContain(Session, bot.BotId);
        await bot.SendAsync(events[0], "DM answer", Token);
        await bot.SendAsync(events[1], "group answer", Token);
        var sends = transport.Requests.Where(r => r.Url.AbsolutePath == "/send").ToArray();
        Assert.Equal(2, sends.Length);
        Assert.Equal(WaSender, sends[0].Body.Text("chatId"));
        Assert.Equal("direct-event", sends[0].Body.Text("replyTo"));
        Assert.Equal(WaGroup, sends[1].Body.Text("chatId"));
        Assert.Equal("group-event", sends[1].Body.Text("replyTo"));
        Assert.Equal("group answer", sends[1].Body.Text("message"));
        Assert.All(sends, request => Assert.Equal(HttpMethod.Post, request.Method));
        Assert.Equal(["/auth-proof", "/health", "/auth-proof", "/health", "/messages",
            "/auth-proof", "/health", "/send", "/auth-proof", "/health", "/send"],
            transport.Requests.Select(r => r.Url.AbsolutePath));
        Assert.Equal(4, transport.Requests.Where(r => r.Challenge != null).Select(r => r.Challenge).Distinct().Count());
        Assert.All(transport.Requests, request =>
        {
            Assert.True(request.Url.IsLoopback);
            Assert.DoesNotContain(BridgeSecret, request.Url.AbsoluteUri);
        });
    }

    [Fact]
    public async Task Only_the_first_chunk_of_a_long_reply_quotes_the_source()
    {
        using var transport = new Transport(Respond);
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(WhatsAppEnv()), client);
        await bot.IdentifyAsync(Token);
        var input = bot.Parse(Sample("WhatsAppText").Field("events")[0])!;
        string reply = new string('a', 4095) + "🙌 tail";
        await bot.SendAsync(input, reply, Token);
        var bodies = transport.Requests.Where(r => r.Url.AbsolutePath == "/send").Select(r => r.Body).ToArray();
        Assert.Equal(2, bodies.Length);
        Assert.Equal(input.EventId, bodies[0].Text("replyTo"));
        Assert.Equal(JsonValueKind.Undefined, bodies[1].Field("replyTo").ValueKind);
        Assert.Equal(reply, string.Concat(bodies.Select(b => b.Text("message"))));
    }

    [Fact]
    public async Task No_bearer_or_user_content_is_sent_to_a_listener_that_did_not_prove_its_identity()
    {
        using var transport = new Transport(_ => Json(new { authProof = new string('0', 64) }));
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(WhatsAppEnv()), client);
        var failure = await Assert.ThrowsAsync<ConfigurationFailure>(() => bot.IdentifyAsync(Token));
        var request = Assert.Single(transport.Requests);
        Assert.Equal("/auth-proof", request.Url.AbsolutePath);
        Assert.Null(request.Authorization);
        Assert.Equal(JsonValueKind.Undefined, request.Body.ValueKind);
        Assert.DoesNotContain(BridgeSecret, failure.ToString());
    }

    [Fact]
    public async Task A_replaced_listener_does_not_get_a_credential_or_pending_reply_after_a_successful_poll()
    {
        bool replaced = false;
        using var transport = new Transport(request => replaced ? Json(new { authProof = "invalid" }) : Respond(request));
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(WhatsAppEnv()), client);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        await bot.PollOnceAsync(events.Add, Token);
        replaced = true;
        await Assert.ThrowsAsync<ConfigurationFailure>(() => bot.SendAsync(events[0], "private", Token));
        Assert.Null(transport.Requests.Last().Authorization);
        Assert.DoesNotContain(transport.Requests, r => r.Url.AbsolutePath == "/send");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Other_session_or_unhealthy_bridge_is_rejected_before_draining_messages(bool wrongPath)
    {
        using var transport = new Transport(request => request.Url.AbsolutePath == "/auth-proof"
            ? Proof(request) : Json(new { status = "connected", healthy = wrongPath, session = wrongPath ? Session + "-other" : Session }));
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(WhatsAppEnv()), client);
        if (wrongPath)
            await Assert.ThrowsAsync<ConfigurationFailure>(() => bot.IdentifyAsync(Token));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => bot.IdentifyAsync(Token));
        Assert.Equal(["/auth-proof", "/health"], transport.Requests.Select(r => r.Url.AbsolutePath));
    }

    [Fact]
    public async Task Denied_senders_owner_echoes_broadcasts_attachments_and_ambient_groups_are_never_admitted()
    {
        var samples = Sample("WhatsAppText").Field("events");
        JsonObject Event(int index, Action<JsonObject> change)
        {
            var c = JsonNode.Parse(samples[index].GetRawText())!.AsObject();
            change(c);
            return c;
        }
        JsonObject[] invalid =
        [
            Event(0, e => e["fromOwner"] = true),
            Event(0, e => e["readReceiptKey"]!["fromMe"] = true),
            Event(0, e => e["senderId"] = WaBot),
            Event(0, e => e["chatId"] = "status@broadcast"),
            Event(0, e => e["chatId"] = "15550111223@s.whatsapp.net"),
            Event(0, e => e["chatId"] = WaGroup),
            Event(0, e => e["event"] = "session_health"),
            Event(0, e => e["event"] = "delivery_status"),
            Event(0, e => e["hasMedia"] = true),
            Event(0, e => e["nativeType"] = "reactionMessage"),
            Event(0, e => { e["senderId"] = "15550000001@lid"; e["chatId"] = "15550000001@lid"; }),
            Event(1, e => e["senderId"] = "15550009999@s.whatsapp.net"),
            Event(1, e => e["chatId"] = "9999999@g.us"),
            Event(1, e => e["isGroup"] = false),
            Event(1, e => { e["mentionedIds"] = new JsonArray(); e["body"] = "order@15551234567"; }),
            Event(1, e => { e["mentionedIds"] = new JsonArray(); e["body"] = "@155512345678 hello"; }),
            Event(1, e => { e["mentionedIds"] = new JsonArray(); e["body"] = "ambient"; })
        ];
        using var transport = new Transport(r => r.Url.AbsolutePath == "/messages" ? Json(invalid) : Respond(r));
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(WhatsAppEnv()), client);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        await bot.PollOnceAsync(events.Add, Token);
        Assert.Empty(events);
    }

    [Fact]
    public async Task Resolved_phone_preserves_its_route_when_a_LID_chat_is_reported()
    {
        using var transport = new Transport(Respond);
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(WhatsAppEnv()), client);
        await bot.IdentifyAsync(Token);
        var original = Sample("WhatsAppText").Field("events")[0];
        var message = JsonNode.Parse(original.GetRawText())!;
        message["chatId"] = "9999@lid";
        message["senderId"] = "15550000001:4@s.whatsapp.net";
        var parsed = bot.Parse(JsonSerializer.SerializeToElement(message))!;
        Assert.Equal(bot.Parse(original)!.ScopeId, parsed.ScopeId);
        Assert.Equal(WaSender, parsed.ChatId);
        Assert.True(bot.Settings.Permits(parsed, bot.BotId));
    }

    [Fact]
    public async Task Explicitly_disabled_DM_or_group_access_is_not_overridden_by_an_allowlist()
    {
        var env = WhatsAppEnv();
        env["WHATSAPP_GROUP_POLICY"] = "disabled";
        env["WHATSAPP_DM_POLICY"] = "disabled";
        using var transport = new Transport(Respond);
        using var client = new HttpClient(transport);
        var bot = new WhatsAppAdapter(Settings(env), client);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        await bot.PollOnceAsync(events.Add, Token);
        Assert.Empty(events);
    }
}
