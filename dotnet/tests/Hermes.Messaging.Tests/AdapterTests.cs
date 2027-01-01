using System.Text.Json;
using static Hermes.Messaging.Tests.Fixture;

namespace Hermes.Messaging.Tests;

public sealed class AdapterTests
{
    [Theory]
    [InlineData("telegram", "")]
    [InlineData("telegram", "*")]
    [InlineData("discord", "43, *")]
    [InlineData("discord", "someone")]
    [InlineData("slack", "C000")]
    [InlineData("slack", "user@example.org")]
    public void No_empty_or_wildcard_sender_access(string platform, string users)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Settings(platform, users));
        Assert.DoesNotContain("500:example", error.Message);
    }

    [Fact]
    public void No_implicit_activation_or_secret_in_diagnostics()
    {
        Assert.Empty(AdapterSettings.Load(_ => null));
        var error = Assert.Throws<InvalidOperationException>(() => AdapterSettings.Load(key =>
            key == "TELEGRAM_BOT_TOKEN" ? "example/secret" : null));
        Assert.DoesNotContain("example/secret", error.ToString());
        var message = new IncomingMessage("slack", "bot", "user", "channel", "thread", "event", "private text", true, false);
        Assert.DoesNotContain("private text", message.ToString());
        Assert.DoesNotContain("user", message.ToString());
        Assert.DoesNotContain("500:example", Settings("telegram", "1").ToString()!);
    }

    [Fact]
    public async Task Telegram_moves_offset_after_admission_and_delivers_to_the_same_topic()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var handler = new FixtureHttp(TelegramIdentity, """
            {"ok":true,"result":[
                {"update_id":13,"message":{"message_id":51,"from":{"id":12,"is_bot":false},"chat":{"id":-120,"type":"supergroup"},"is_topic_message":true,"message_thread_id":9,"text":"@ExampleBot help me"}},
                {"update_id":14,"message":{"message_id":52,"from":{"id":12,"is_bot":true},"chat":{"id":12,"type":"private"},"text":"bot"}}
            ]}
            """, "ignored", Success)
        {
            Received = count => { if (count == 3) stop.Cancel(); }
        };
        using var http = new HttpClient(handler);
        var adapter = new TelegramAdapter(Settings("telegram", "12", "-120"), http);
        await adapter.IdentifyAsync(stop.Token);
        var messages = new List<IncomingMessage>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.ListenAsync(messages.Add, stop.Token));
        var message = Assert.Single(messages);
        Assert.True(adapter.Settings.Permits(message, adapter.BotId));
        Assert.Equal("9", message.ThreadId);
        Assert.Equal("help me", message.Text);
        Assert.Equal(15, handler.Requests[2].Body.Number("offset"));
        Assert.Null(handler.Requests[1].Body.Number("offset"));

        await adapter.SendAsync(message, "a reply", TestContext.Current.CancellationToken);
        var result = handler.Requests.Last();
        Assert.EndsWith("/sendMessage", result.Url);
        Assert.Equal(-120, result.Body.Number("chat_id"));
        Assert.Equal(9, result.Body.Number("message_thread_id"));
        Assert.Equal("a reply", result.Body.Text("text"));
        Assert.True(result.Body.Field("link_preview_options").True("is_disabled"));
    }

    [Fact]
    public async Task Telegram_denies_anonymous_senders_mismatched_peers_and_unaddressed_group_traffic()
    {
        using var http = new HttpClient(new FixtureHttp(TelegramIdentity));
        var adapter = new TelegramAdapter(Settings("telegram", "12", "-120"), http);
        await adapter.IdentifyAsync(TestContext.Current.CancellationToken);
        IncomingMessage? Parse(string text, int chat = -120, string type = "group", bool anonymous = false) =>
            adapter.Parse(JsonSerializer.SerializeToElement(new
            {
                message = new
                {
                    message_id = 11, @from = new { id = 12, is_bot = false }, chat = new { id = chat, type },
                    text, sender_chat = anonymous ? new { id = -120 } : null
                }
            }));

        Assert.Null(Parse("hello", 99, "private"));
        Assert.Null(Parse("@ExampleBot hello", anonymous: true));
        Assert.Null(Parse("/start@OtherBot"));
        Assert.False(adapter.Settings.Permits(Parse("hello")!, adapter.BotId));
        Assert.False(adapter.Settings.Permits(Parse("@ExampleBotX hello")!, adapter.BotId));
        Assert.False(adapter.Settings.Permits(Parse("@ExampleBot hello", -121)!, adapter.BotId));
        Assert.True(adapter.Settings.Permits(Parse("hello", 12, "private")!, adapter.BotId));
        Assert.Equal("/start", Parse("/start@examplebot")!.Text);
    }

    [Fact]
    public async Task Slack_acks_all_envelopes_and_replies_in_thread_with_the_bot_token()
    {
        using var httpHandler = new FixtureHttp(SlackIdentity, Success);
        using var http = new HttpClient(httpHandler);
        var adapter = new SlackAdapter(Settings("slack", "U123", "C20"), http);
        var token = TestContext.Current.CancellationToken;
        await adapter.IdentifyAsync(token);
        using var socket = new FixtureSocket(
            """{"type":"hello"}""",
            """{"type":"events_api","envelope_id":"a","payload":{"team_id":"T123","event":{"type":"app_mention","channel":"C20","user":"U123","text":"<@UBOT> hi","ts":"601.888"}}}""",
            """{"type":"events_api","envelope_id":"b","payload":{"team_id":"T123","event":{"type":"message","channel":"C20","user":"U123","text":"self relay","ts":"601.889","bot_id":"B10"}}}""",
            """{"type":"events_api","envelope_id":"c","payload":{"team_id":"T999","event":{"type":"message","channel":"D10","user":"U123","text":"wrong team","ts":"601.888"}}}""",
            """{"type":"disconnect"}""");
        var messages = new List<IncomingMessage>();
        await adapter.ReceiveEventsAsync(socket, messages.Add, token);

        Assert.Equal(["a", "b", "c"], socket.Sent.Select(frame => frame.Text("envelope_id")));
        var message = Assert.Single(messages);
        Assert.True(adapter.Settings.Permits(message, adapter.BotId));
        Assert.Equal("hi", message.Text);
        Assert.Equal("601.888", message.ThreadId);
        await adapter.SendAsync(message, "reply", token);
        var sent = httpHandler.Requests.Last();
        Assert.Equal("Bearer 500:example", sent.Authorization);
        Assert.Equal("https://slack.com/api/chat.postMessage", sent.Url);
        Assert.Equal("C20", sent.Body.Text("channel"));
        Assert.Equal("601.888", sent.Body.Text("thread_ts"));
        Assert.False(sent.Body.True("mrkdwn"));
        Assert.False(sent.Body.True("unfurl_links"));
    }

    [Fact]
    public async Task Discord_handshakes_answers_heartbeat_resumes_at_sequence_and_blocks_bot_mentions()
    {
        using var handler = new FixtureHttp(DiscordIdentity, """{"id":"87"}""");
        using var http = new HttpClient(handler);
        var adapter = new DiscordAdapter(Settings("discord", "12", "100"), http);
        var token = TestContext.Current.CancellationToken;
        await adapter.IdentifyAsync(token);
        const string hello = """{"op":10,"d":{"heartbeat_interval":45000}}""";
        using var socket = new FixtureSocket(hello,
            """{"op":0,"t":"READY","s":1,"d":{"user":{"id":"500"},"session_id":"fixture","resume_gateway_url":"wss://gateway-us-east.discord.gg/"}}""",
            """{"op":0,"t":"MESSAGE_CREATE","s":2,"d":{"id":"42","channel_id":"100","guild_id":"2","author":{"id":"12"},"content":"<@!500> hello"}}""",
            """{"op":0,"t":"MESSAGE_CREATE","s":3,"d":{"id":"43","channel_id":"100","author":{"id":"12","bot":true},"content":"ignore"}}""",
            """{"op":1}""",
            """{"op":11}""",
            """{"op":7}""");
        var events = new List<IncomingMessage>();
        await adapter.ReceiveEventsAsync(socket, events.Add, token);
        Assert.Equal(2, socket.Sent[0].Number("op"));
        Assert.Equal(4608, socket.Sent[0].Field("d").Number("intents"));
        Assert.Contains(socket.Sent, frame => frame.Number("op") == 1 && frame.Number("d") == 3);
        using var resume = new FixtureSocket(hello, """{"op":7}""");
        await adapter.ReceiveEventsAsync(resume, events.Add, token);
        Assert.Equal(6, resume.Sent[0].Number("op"));
        Assert.Equal(3, resume.Sent[0].Field("d").Number("seq"));
        var message = Assert.Single(events);
        Assert.Equal("hello", message.Text);
        Assert.True(adapter.Settings.Permits(message, adapter.BotId));
        await adapter.SendAsync(message, "@everyone", token);
        var sent = handler.Requests.Last();
        Assert.Equal("Bot 500:example", sent.Authorization);
        Assert.Equal("https://discord.com/api/v10/channels/100/messages", sent.Url);
        Assert.Equal(0, sent.Body.Field("allowed_mentions").Field("parse").GetArrayLength());
        Assert.Equal("42", sent.Body.Field("message_reference").Text("message_id"));
    }

    [Theory]
    [InlineData("ws://gateway.discord.gg/")]
    [InlineData("wss://gateway.discord.gg.unrelated.test/")]
    [InlineData("wss://user@gateway.discord.gg/")]
    [InlineData("wss://gateway.discord.gg:43/")]
    [InlineData("wss://otherdiscord.gg/")]
    public void Refuse_untrusted_socket_origins_before_sending_tokens(string address) =>
        Assert.Throws<ConfigurationFailure>(() => PlatformAdapter.SocketUrl(address, "discord.gg"));

    [Fact]
    public void Chunking_preserves_utf16_pairs_and_all_characters()
    {
        string text = "abc🌱✨def\nlongword🌍abcdef";
        var parts = PlatformAdapter.Chunks(text, 4).ToArray();
        Assert.Equal(text, string.Concat(parts));
        Assert.All(parts, part =>
        {
            Assert.InRange(part.Length, 1, 4);
            Assert.False(char.IsHighSurrogate(part[^1]));
            Assert.False(char.IsLowSurrogate(part[0]));
        });
    }
}
