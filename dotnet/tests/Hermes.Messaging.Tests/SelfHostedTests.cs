using System.Text.Json;

namespace Hermes.Messaging.Tests;

public sealed class SelfHostedTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-adapters-");
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Server = "https://example.test/teams";
    private const string MatrixIdentity = """{"user_id":"@hermes:example.test"}""";
    private const string MatrixUser = "@alice:example.test";
    private const string MatrixBot = "@hermes:example.test";
    private const string Room = "!demo:example.test";
    private const string MattermostAccount = "bbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string MattermostUser = "aaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Channel = "cccccccccccccccccccccccccc";
    private const string MattermostIdentity = """{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbb","username":"hermes","is_bot":true}""";
    private const string Human = """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaa","is_bot":false}""";
    private const string Ready = """{"status":"OK","seq_reply":1}""";

    private static AdapterSettings Matrix(string server = Server, string user = MatrixUser, string room = Room, string? mode = null)
    {
        var env = new Dictionary<string, string?>
        {
            ["MATRIX_HOMESERVER"] = server,
            ["MATRIX_ACCESS_TOKEN"] = "matrix-token",
            ["MATRIX_ALLOWED_USERS"] = user,
            ["MATRIX_ALLOWED_ROOMS"] = room,
            ["MATRIX_E2EE_MODE"] = mode
        };
        return Assert.Single(AdapterSettings.Load(env.GetValueOrDefault));
    }

    private static AdapterSettings Mattermost(string server = Server, string user = MattermostUser, string? mode = null)
    {
        var env = new Dictionary<string, string?>
        {
            ["MATTERMOST_URL"] = server,
            ["MATTERMOST_TOKEN"] = "mm-token",
            ["MATTERMOST_ALLOWED_USERS"] = user,
            ["MATTERMOST_ALLOWED_CHANNELS"] = Channel,
            ["MATTERMOST_REPLY_MODE"] = mode
        };
        return Assert.Single(AdapterSettings.Load(env.GetValueOrDefault));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://example.test")]
    [InlineData("https://user:secret@example.test")]
    [InlineData("https://example.test/?access_token=secret")]
    [InlineData("https://example.test/#secret")]
    public void Server_credentials_stay_in_headers_and_are_never_sent_over_plaintext(string server)
    {
        var mx = Assert.Throws<InvalidOperationException>(() => Matrix(server));
        var mm = Assert.Throws<InvalidOperationException>(() => Mattermost(server));
        Assert.DoesNotContain("secret", mx.Message + mm.Message);
        Assert.DoesNotContain("matrix-token", mx.Message);
        Assert.DoesNotContain("mm-token", mm.Message);
    }

    [Fact]
    public void Unsafe_or_ambiguous_environment_settings_cannot_enable_access()
    {
        Assert.Throws<InvalidOperationException>(() => Matrix(user: "*"));
        Assert.Throws<InvalidOperationException>(() => Matrix(user: "alice"));
        Assert.Throws<InvalidOperationException>(() => Matrix(room: ""));
        Assert.Throws<InvalidOperationException>(() => Matrix(room: "#alias:example.test"));
        Assert.Throws<InvalidOperationException>(() => Matrix(mode: "optional"));
        Assert.Throws<InvalidOperationException>(() => Matrix(mode: "required"));
        Assert.Throws<InvalidOperationException>(() => Mattermost(user: "*"));
        Assert.Throws<InvalidOperationException>(() => Mattermost(user: "alice"));
        Assert.Throws<InvalidOperationException>(() => Mattermost(mode: "bad"));
    }

    private static JsonElement MatrixMessage(string text = "@hermes:example.test: hello", string user = MatrixUser,
        string type = "m.text", string? relation = null, bool mention = false)
    {
        var content = new Dictionary<string, object> { ["msgtype"] = type, ["body"] = text };
        if (relation != null)
            content["m.relates_to"] = new { rel_type = relation, event_id = "$root" };
        if (mention)
            content["m.mentions"] = new { user_ids = new[] { MatrixBot } };
        return JsonSerializer.SerializeToElement(new { sender = user, type = "m.room.message", event_id = "$message", content });
    }

    private static string Sync(string cursor, params JsonElement[] events) =>
        JsonSerializer.Serialize(new
        {
            next_batch = cursor,
            rooms = new { join = new Dictionary<string, object> { [Room] = new { timeline = new { events } } } }
        });

    [Fact]
    public async Task Matrix_skips_old_messages_preserves_the_cursor_and_replies_in_thread_after_restart()
    {
        var events = new List<IncomingMessage>();
        using (var ledger = new MessageLedger(Database))
        using (var http = new HttpClient(new FixtureHttp(MatrixIdentity, Sync("s1/+", MatrixMessage()))))
        {
            var adapter = new MatrixAdapter(Matrix(), http, ledger);
            await adapter.IdentifyAsync(Token);
            await adapter.SyncOnceAsync(events.Add, Token);
            Assert.Empty(events);
        }

        string next = Sync("s2", MatrixMessage("hello"), MatrixMessage(user: MatrixBot),
            MatrixMessage(user: "@other:example.test"), MatrixMessage(type: "m.notice"),
            MatrixMessage(relation: "m.replace"), MatrixMessage("@hermes:example.test-fake hello"),
            MatrixMessage("hello", relation: "m.thread", mention: true));
        using var handler = new FixtureHttp(MatrixIdentity, next, "no-state", "no-state", """{"event_id":"$reply"}""", Sync("s3"));
        using var client = new HttpClient(handler);
        using var reopened = new MessageLedger(Database);
        var bot = new MatrixAdapter(Matrix(), client, reopened);
        await bot.IdentifyAsync(Token);
        await bot.SyncOnceAsync(events.Add, Token);
        var input = Assert.Single(events);
        Assert.Equal(MatrixUser, input.SenderId);
        Assert.Equal(Room, input.ChatId);
        Assert.Equal("$root", input.ThreadId);
        Assert.Equal("hello", input.Text);
        Assert.False(input.Direct);
        Assert.Contains("since=s1%2F%2B", handler.Requests[1].Url);
        Assert.Contains("/rooms/%21demo%3Aexample.test/state/m.room.encryption", handler.Requests[2].Url);

        await bot.SendAsync(input, "answer", Token);
        var sent = handler.Requests[4];
        Assert.Equal(HttpMethod.Put, sent.Method);
        Assert.StartsWith(Server + "/_matrix/client/v3/rooms/%21demo%3Aexample.test/send/m.room.message/", sent.Url);
        Assert.Equal("m.notice", sent.Body.Text("msgtype"));
        Assert.Equal("answer", sent.Body.Text("body"));
        Assert.Equal("$root", sent.Body.Field("m.relates_to").Text("event_id"));
        Assert.Equal("m.thread", sent.Body.Field("m.relates_to").Text("rel_type"));
        await bot.SyncOnceAsync(events.Add, Token);
        Assert.Contains("since=s2", handler.Requests.Last().Url);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("Bearer matrix-token", request.Authorization);
            Assert.DoesNotContain("matrix-token", request.Url);
        });
    }

    [Fact]
    public async Task Matrix_never_sends_plaintext_when_room_encryption_changes_or_state_is_uncertain()
    {
        string encrypted = """{"algorithm":"m.megolm.v1.aes-sha2"}""";
        using var handler = new FixtureHttp(MatrixIdentity, Sync("s0"), Sync("s1", MatrixMessage()), encrypted,
            Sync("s2", MatrixMessage()), "unauthorized", Sync("s3", MatrixMessage()), "not-found",
            Sync("s4", MatrixMessage()), "no-state", encrypted);
        using var client = new HttpClient(handler);
        using var ledger = new MessageLedger(Database);
        var bot = new MatrixAdapter(Matrix(), client, ledger);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        for (int i = 0; i < 3; i++)
            await bot.SyncOnceAsync(events.Add, Token);
        await Assert.ThrowsAsync<PlatformFailure>(() => bot.SyncOnceAsync(events.Add, Token));
        Assert.Empty(events);
        await bot.SyncOnceAsync(events.Add, Token);
        Assert.Contains("since=s2", handler.Requests[8].Url);
        var input = Assert.Single(events);
        Assert.Equal("hello", input.Text);
        await Assert.ThrowsAsync<ConfigurationFailure>(() => bot.SendAsync(input, "secret reply", Token));
        Assert.All(handler.Requests, call => Assert.Equal(HttpMethod.Get, call.Method));
    }

    [Fact]
    public async Task Matrix_does_not_confirm_a_batch_when_durable_admission_failed()
    {
        using var handler = new FixtureHttp(MatrixIdentity, Sync("zero"),
            Sync("one", MatrixMessage()), "no-state", Sync("one", MatrixMessage()), "no-state");
        using var client = new HttpClient(handler);
        using var ledger = new MessageLedger(Database);
        var bot = new MatrixAdapter(Matrix(), client, ledger);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        await bot.SyncOnceAsync(events.Add, Token);
        await Assert.ThrowsAsync<IOException>(() => bot.SyncOnceAsync(_ => throw new IOException(), Token));
        await bot.SyncOnceAsync(events.Add, Token);
        Assert.Single(events);
        Assert.Contains("since=zero", handler.Requests[4].Url);
    }

    private static string Post(string text = "@hermes hello", string author = MattermostUser, string channel = Channel,
        string type = "O", string? root = null, bool webhook = false, string? kind = "") =>
        JsonSerializer.Serialize(new
        {
            @event = "posted",
            data = new
            {
                channel_type = type,
                post = JsonSerializer.Serialize(new
                {
                    id = "post-id", channel_id = channel, user_id = author, message = text, root_id = root,
                    type = kind, props = new { from_webhook = webhook }
                })
            }
        });

    [Fact]
    public async Task Mattermost_checks_challenge_account_and_room_before_posting_an_unpinged_thread_reply()
    {
        using var handler = new FixtureHttp(MattermostIdentity, """{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaa","is_bot":true}""",
            Human, """{"id":"reply"}""");
        using var http = new HttpClient(handler);
        var bot = new MattermostAdapter(Mattermost(), http);
        await bot.IdentifyAsync(Token);
        Assert.Equal("wss://example.test/teams/api/v4/websocket", bot.SocketEndpoint.AbsoluteUri);
        var events = new List<IncomingMessage>();
        using var socket = new FixtureSocket(Post(), Ready, Post(author: MattermostAccount), Post("not mentioned"),
            Post("@hermes-other test"), Post(kind: "system_join_channel"), Post(webhook: true),
            Post(author: "unknown"), Post(channel: "unknown"), Post(), Post("@Hermes: accepted", root: "root"));
        await Assert.ThrowsAsync<SocketClosed>(() => bot.ReceiveEventsAsync(socket, events.Add, Token));
        var challenge = Assert.Single(socket.Sent);
        Assert.Equal("authentication_challenge", challenge.Text("action"));
        Assert.Equal("mm-token", challenge.Field("data").Text("token"));
        var input = Assert.Single(events);
        Assert.Equal("accepted", input.Text);
        Assert.Equal("root", input.ThreadId);
        Assert.Equal(Channel, input.ChatId);
        Assert.Equal(MattermostUser, input.SenderId);
        await bot.SendAsync(input, "reply to @all", Token);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(Server + "/api/v4/users/" + MattermostUser, handler.Requests[1].Url);
        var sent = handler.Requests.Last();
        Assert.Equal(Server + "/api/v4/posts", sent.Url);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("root", sent.Body.Text("root_id"));
        Assert.True(sent.Body.Field("props").True("disable_mentions"));
        Assert.Equal("reply to @all", sent.Body.Text("message"));
        Assert.All(handler.Requests, request => Assert.Equal("Bearer mm-token", request.Authorization));
    }

    [Fact]
    public async Task Mattermost_thread_mode_starts_a_channel_thread_but_preserves_direct_chats()
    {
        using var http = new HttpClient(new FixtureHttp(MattermostIdentity, Human, Human));
        var bot = new MattermostAdapter(Mattermost(mode: "thread"), http);
        await bot.IdentifyAsync(Token);
        var events = new List<IncomingMessage>();
        using var socket = new FixtureSocket(Ready, Post(), Post("direct", type: "D"));
        await Assert.ThrowsAsync<SocketClosed>(() => bot.ReceiveEventsAsync(socket, events.Add, Token));
        Assert.Equal(2, events.Count);
        Assert.Equal("post-id", events[0].ThreadId);
        Assert.True(events[1].Direct);
        Assert.Null(events[1].ThreadId);
    }

    [Fact]
    public async Task Mattermost_rejected_authentication_never_processes_a_post()
    {
        using var http = new HttpClient(new FixtureHttp(MattermostIdentity));
        var bot = new MattermostAdapter(Mattermost(), http);
        await bot.IdentifyAsync(Token);
        using var socket = new FixtureSocket("""{"seq_reply":1,"status":"FAIL"}""", Post());
        var events = new List<IncomingMessage>();
        await Assert.ThrowsAsync<ConfigurationFailure>(() => bot.ReceiveEventsAsync(socket, events.Add, Token));
        Assert.Empty(events);
    }

    public void Dispose() => _home.Delete(true);
}
