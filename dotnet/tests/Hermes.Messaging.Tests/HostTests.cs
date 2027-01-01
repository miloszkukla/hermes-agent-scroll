using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using static Hermes.Messaging.Tests.Fixture;

namespace Hermes.Messaging.Tests;

public sealed class HostTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-messaging-host-");
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Documented_configuration_selects_only_bots_with_complete_settings()
    {
        var env = new Dictionary<string, string?>
        {
            ["TELEGRAM_BOT_TOKEN"] = "500:example",
            ["TELEGRAM_ALLOWED_USERS"] = "12, 34",
            ["TELEGRAM_ALLOWED_CHANNELS"] = "-10012345",
            ["DISCORD_BOT_TOKEN"] = "discord-example",
            ["DISCORD_ALLOWED_USERS"] = "123456789012345678",
            ["SLACK_BOT_TOKEN"] = "xoxb-example",
            ["SLACK_APP_TOKEN"] = "xapp-example",
            ["SLACK_ALLOWED_USERS"] = "U012345",
            ["MATRIX_HOMESERVER"] = "https://matrix.example.test",
            ["MATRIX_ACCESS_TOKEN"] = "matrix-example",
            ["MATRIX_ALLOWED_USERS"] = "@alice:example.test",
            ["MATRIX_ALLOWED_ROOMS"] = "!room:example.test",
            ["MATTERMOST_URL"] = "https://chat.example.test",
            ["MATTERMOST_TOKEN"] = "mattermost-example",
            ["MATTERMOST_ALLOWED_USERS"] = "aaaaaaaaaaaaaaaaaaaaaaaaaa"
        };
        foreach (var (key, value) in BridgeFixtures.SignalEnv().Concat(BridgeFixtures.WhatsAppEnv()))
            env.Add(key, value);
        var settings = AdapterSettings.Load(env.GetValueOrDefault);
        Assert.Equal(["telegram", "discord", "slack", "matrix", "mattermost", "signal", "whatsapp"], settings.Select(s => s.Platform));
        Assert.Contains("34", settings[0].Users);
        Assert.Contains("-10012345", settings[0].Channels);
        Assert.Empty(settings[1].Channels);

        env.Remove("SLACK_APP_TOKEN");
        Assert.Throws<InvalidOperationException>(() => AdapterSettings.Load(env.GetValueOrDefault));
        env.Remove("SLACK_BOT_TOKEN");
        Assert.DoesNotContain(AdapterSettings.Load(env.GetValueOrDefault), item => item.Platform == "slack");
    }

    [Theory]
    [InlineData("signal", "/api/v1/check")]
    [InlineData("whatsapp", "/auth-proof")]
    public async Task Host_initializes_bridges_using_the_local_transport_and_redacts_authentication_errors(string platform, string path)
    {
        using var ledger = new MessageLedger(Database);
        using var external = new BridgeFixtures.Transport(_ => throw new InvalidOperationException("Unexpected network request."));
        using var local = new BridgeFixtures.Transport(_ => new(HttpStatusCode.Unauthorized));
        using var client = new HttpClient(external);
        using var bridge = new HttpClient(local);
        var env = platform == "signal" ? BridgeFixtures.SignalEnv() : BridgeFixtures.WhatsAppEnv();
        var logs = new List<string>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MessagingHost.RunConfiguredAsync(AdapterSettings.Load(env.GetValueOrDefault), ledger, client,
                (_, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(), Token, logs.Add, bridge));
        Assert.Empty(external.Requests);
        var request = Assert.Single(local.Requests);
        Assert.Equal(path, request.Url.AbsolutePath);
        Assert.Null(request.Authorization);
        Assert.Contains(platform, failure.Message);
        Assert.DoesNotContain(BridgeFixtures.BridgeSecret, failure.ToString());
        Assert.DoesNotContain(BridgeFixtures.Account, failure.ToString());
        Assert.Empty(logs);
    }

    [Fact]
    public async Task WhatsApp_host_routes_listed_DMs_and_rejects_groups_until_the_group_policy_is_enabled()
    {
        using var ledger = new MessageLedger(Database);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var local = new BridgeFixtures.Transport(request =>
        {
            if (request.Url.AbsolutePath == "/send")
                sent.TrySetResult();
            return WhatsAppTests.Respond(request);
        });
        using var bridge = new HttpClient(local);
        using var client = new HttpClient(new FixtureHttp());
        var env = BridgeFixtures.WhatsAppEnv();
        env.Remove("WHATSAPP_GROUP_POLICY");
        var inputs = new List<IncomingMessage>();
        var run = MessagingHost.RunConfiguredAsync(AdapterSettings.Load(env.GetValueOrDefault), ledger, client,
            (_, _) => Task.FromResult("dm-session"),
            (_, message, _) =>
            {
                inputs.Add(message);
                return Task.FromResult("answer");
            }, stop.Token, localClient: bridge);
        try { await sent.Task.WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        var accepted = Assert.Single(inputs);
        Assert.True(accepted.Direct);
        Assert.Equal("dm-session", ledger.GetRoute(accepted.ScopeId));
        var reply = Assert.Single(local.Requests, request => request.Url.AbsolutePath == "/send");
        Assert.Equal(BridgeFixtures.WaSender, reply.Body.Text("chatId"));
        Assert.Equal("answer", reply.Body.Text("message"));
        Assert.Null(ledger.Take("whatsapp", accepted.BotId));
    }

    [Fact]
    public async Task Host_authenticates_polls_admits_deduplicates_and_delivers_until_cancellation()
    {
        using var ledger = new MessageLedger(Database);
        using var handler = new Poller();
        using var http = new HttpClient(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var logs = new List<string>();
        var conversations = new List<string>();
        var prompts = new List<(string Session, string Text)>();
        var run = MessagingHost.RunConfiguredAsync([Settings("telegram", "12")], ledger, http,
            (message, _) =>
            {
                conversations.Add(message.ScopeId);
                return Task.FromResult("chat-" + conversations.Count);
            },
            (session, message, _) =>
            {
                prompts.Add((session, message.Text));
                return Task.FromResult("hello back");
            }, stop.Token, logs.Add);
        try { await Task.WhenAll(handler.Completed.Task, handler.Polling.Task).WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal([("chat-1", "private prompt")], prompts);
        Assert.Equal(2, conversations.Count);
        Assert.Equal(conversations[0], conversations[1]);
        Assert.Equal("chat-2", ledger.GetRoute(conversations[0]));
        Assert.Equal(["hello back", "Connected to your current chat.", "Started a new chat."], handler.Sent);
        Assert.Equal(6, handler.Offset);
        Assert.Single(logs);
        Assert.DoesNotContain("private", logs[0]);
        Assert.DoesNotContain("500:example", logs[0]);
    }

    [Fact]
    public async Task Paused_host_still_polls_and_answers_authorized_messages_without_starting_conversations()
    {
        using var ledger = new MessageLedger(Database);
        using var handler = new Poller();
        using var http = new HttpClient(handler);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var logs = new List<string>();
        int creates = 0, calls = 0;
        var run = MessagingHost.RunConfiguredAsync([Settings("telegram", "12")], ledger, http,
            (_, _) => Task.FromResult("chat-" + ++creates), (_, _, _) => Task.FromResult("reply " + ++calls),
            stop.Token, logs.Add, isPaused: () => true);
        try { await Task.WhenAll(handler.Completed.Task, handler.Polling.Task).WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(0, creates);
        Assert.Equal(0, calls);
        Assert.Equal([MessagingHost.PausedReply, "Connected. Hermes is paused.", MessagingHost.PausedReply], handler.Sent);
        Assert.Equal(6, handler.Offset);
        Assert.DoesNotContain("private", Assert.Single(logs));
    }

    [Fact]
    public async Task Host_rejects_bad_credentials_without_including_the_request_url_in_the_error()
    {
        using var ledger = new MessageLedger(Database);
        using var http = new HttpClient(new FixtureHttp("unauthorized"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MessagingHost.RunConfiguredAsync([Settings("telegram", "12")], ledger, http,
                (_, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(), Token));
        Assert.Contains("telegram", error.Message);
        Assert.DoesNotContain("500:example", error.ToString());
    }

    [Fact]
    public void Passing_an_existing_foreign_database_does_not_create_messaging_tables()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "CREATE TABLE sessions (id TEXT)";
        cmd.ExecuteNonQuery();
        Assert.Throws<InvalidDataException>(() => new MessageLedger(Database));
        cmd.CommandText = "SELECT group_concat(name) FROM sqlite_schema WHERE type='table'";
        Assert.Equal("sessions", cmd.ExecuteScalar());
    }

    private sealed class Poller : HttpMessageHandler
    {
        private readonly TaskCompletionSource _statusSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Polling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<string> Sent { get; } = [];
        internal long? Offset { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(token));
            if (request.RequestUri!.AbsolutePath.EndsWith("/getMe", StringComparison.Ordinal))
                return Ok(TelegramIdentity);
            if (request.RequestUri.AbsolutePath.EndsWith("/getUpdates", StringComparison.Ordinal))
            {
                if (body.Number("offset") is long offset)
                {
                    // A reset during generation intentionally withdraws outstanding replies.
                    // This fixture tests a reset after the prior prompt and status were answered.
                    if (offset == 5)
                    {
                        await _statusSent.Task.WaitAsync(token);
                        return Ok(JsonSerializer.Serialize(new { ok = true, result = new[] { Update(5, 12, "!new") } }));
                    }
                    Offset = offset;
                    Polling.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                static object Update(int id, int sender, string text) => new
                {
                    update_id = id,
                    message = new
                    {
                        message_id = id, @from = new { id = sender, is_bot = false }, chat = new { id = sender, type = "private" }, text
                    }
                };
                return Ok(JsonSerializer.Serialize(new
                {
                    ok = true,
                    result = new[]
                    {
                        Update(1, 12, "private prompt"), Update(1, 12, "duplicate"), Update(3, 99, "denied"),
                        Update(4, 12, "!status")
                    }
                }));
            }
            Sent.Add(body.Text("text") ?? "");
            if (Sent.Count == 2)
                _statusSent.TrySetResult();
            if (Sent.Count == 3)
                Completed.TrySetResult();
            return Ok(Success);
        }

        private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }

    public void Dispose() => _home.Delete(true);
}
