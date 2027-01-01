using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Hermes.Messaging.Tests.BridgeFixtures;

namespace Hermes.Messaging.Tests;

public sealed class ReportDeliveryTests
{
    private const string Variable = "HERMES_REPORT_DESTINATIONS";
    private const string TelegramSecret = "500:example-report-credential";
    private const string OtherSecret = "synthetic-report-secret";
    private const string Private = "private report text";
    private const string MmAccount = "aaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string MmChannel = "bbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string MmRoot = "cccccccccccccccccccccccccc";

    private static JsonObject Destination(string platform = "telegram", string profile = "bridge", string alias = "weekly")
    {
        (string account, string chat, string? thread) = platform switch
        {
            "telegram" => ("500", "-100123", "9"),
            "discord" => ("505", "123", null),
            "slack" => ("T1/U2", "C20", "1728000000.000123"),
            "matrix" => ("@bot:example.test", "!room:example.test", null),
            "mattermost" => (MmAccount, MmChannel, MmRoot),
            _ => throw new ArgumentOutOfRangeException(nameof(platform))
        };
        var item = new JsonObject
        {
            ["profile"] = profile, ["alias"] = alias, ["platform"] = platform, ["account"] = account, ["chat"] = chat
        };
        if (thread != null)
            item["thread"] = thread;
        return item;
    }

    private static Dictionary<string, string?> EnvironmentFor(JsonObject? profile = null)
    {
        profile ??= Destination();
        string platform = profile["platform"]!.GetValue<string>();
        string prefix = "HERMES_REPORT_" + platform.ToUpperInvariant();
        return new()
        {
            [Variable] = new JsonArray(profile.DeepClone()).ToJsonString(),
            [prefix + "_TOKEN"] = platform == "telegram" ? TelegramSecret : OtherSecret,
            [prefix + "_ALLOWED_CHATS"] = profile["chat"]!.GetValue<string>(),
            [prefix + "_URL"] = $"https://{platform}.example.test"
        };
    }

    private static ReportDestination Resolve(Dictionary<string, string?> env, string? fingerprint = null) =>
        ReportDelivery.Resolve("bridge", "weekly", fingerprint, env.GetValueOrDefault);

    private static async Task<ReportDeliveryResult> Send(Dictionary<string, string?> env, Transport transport,
        string? fingerprint = null, string text = Private, CancellationToken? token = null)
    {
        using var client = new HttpClient(transport, disposeHandler: false);
        return await ReportDelivery.SendAsync("bridge", "weekly", fingerprint ?? Resolve(env).Fingerprint,
            text, env.GetValueOrDefault, client, token ?? Token);
    }

    private static HttpResponseMessage Telegram(Request request) =>
        request.Url.AbsolutePath.EndsWith("/getMe", StringComparison.Ordinal)
            ? Json(new { ok = true, result = new { id = 500, is_bot = true } })
            : Json(new { ok = true, result = new { chat = new { id = -100123 }, message_id = 42, message_thread_id = 9 } });

    [Fact]
    public void Destinations_are_profile_scoped_sorted_and_independent_of_listener_credentials()
    {
        var env = EnvironmentFor();
        env[Variable] = new JsonArray(Destination(), Destination(alias: "audit"),
            Destination(platform: "slack", profile: "other")).ToJsonString();
        env["TELEGRAM_BOT_TOKEN"] = "900:inbound";
        env["TELEGRAM_ALLOWED_CHANNELS"] = "-400";
        var reads = new List<string>();
        var available = ReportDelivery.Destinations("bridge", key =>
        {
            reads.Add(key);
            return env.GetValueOrDefault(key);
        });
        Assert.Equal(["audit", "weekly"], available.Select(d => d.Alias));
        Assert.All(reads, key => Assert.StartsWith("HERMES_REPORT_", key));
        Assert.DoesNotContain("HERMES_REPORT_SLACK_TOKEN", reads);
        Assert.Empty(ReportDelivery.Destinations("another", env.GetValueOrDefault));
        Assert.NotEqual(available[0].Fingerprint, available[1].Fingerprint);
        Assert.Matches("^[a-f0-9]{64}$", available[0].Fingerprint);
        Assert.Contains("-100123", available[1].Address);
        Assert.Contains("thread 9", available[1].Address);
        Assert.DoesNotContain(TelegramSecret, JsonSerializer.Serialize(available));
        Assert.DoesNotContain(TelegramSecret, available[0].ToString());
        env.Remove("HERMES_REPORT_TELEGRAM_TOKEN");
        Assert.Throws<InvalidOperationException>(() => Resolve(env));
        Assert.Empty(AdapterSettings.Load(EnvironmentFor().GetValueOrDefault));
    }

    [Fact]
    public void A_password_rotation_preserves_the_account_and_new_profile_or_address_requires_new_approval()
    {
        var env = EnvironmentFor();
        var original = Resolve(env);
        env["HERMES_REPORT_TELEGRAM_TOKEN"] = "500:new-token";
        Assert.Equal(original, Resolve(env, original.Fingerprint));
        env[Variable] = new JsonArray(Destination(profile: "second")).ToJsonString();
        var other = ReportDelivery.Resolve("second", "weekly", null, env.GetValueOrDefault);
        Assert.NotEqual(original.Fingerprint, other.Fingerprint);
        Assert.Throws<InvalidOperationException>(() => Resolve(env, original.Fingerprint));
        var renamed = Destination();
        renamed["thread"] = "10";
        env[Variable] = new JsonArray(renamed).ToJsonString();
        Assert.NotEqual(original.Fingerprint, Resolve(env).Fingerprint);
        Assert.Throws<InvalidOperationException>(() => Resolve(env, original.Fingerprint));

        var matrix = EnvironmentFor(Destination("matrix"));
        var room = Resolve(matrix);
        matrix["HERMES_REPORT_MATRIX_URL"] = "https://changed.example.test";
        Assert.Throws<InvalidOperationException>(() => Resolve(matrix, room.Fingerprint));
    }

    [Theory]
    [InlineData("alias", "*")]
    [InlineData("alias", "area/another")]
    [InlineData("alias", " weekly")]
    [InlineData("platform", "smtp")]
    [InlineData("platform", "../../../../some-secret")]
    [InlineData("chat", "+1234")]
    [InlineData("chat", "*")]
    [InlineData("chat", "-000123")]
    [InlineData("chat", "-123/other")]
    [InlineData("account", "999")]
    [InlineData("account", "bot")]
    [InlineData("thread", "-111")]
    [InlineData("thread", "0")]
    [InlineData("token", "secretValue")]
    [InlineData("url", "https://foreign.example.test")]
    public void The_destination_map_cannot_configure_credentials_endpoints_wildcards_or_unexpected_IDs(string field, string value)
    {
        var item = Destination();
        item[field] = value;
        var env = EnvironmentFor();
        env[Variable] = new JsonArray(item).ToJsonString();
        var error = Assert.Throws<InvalidOperationException>(() => ReportDelivery.Destinations("bridge", env.GetValueOrDefault));
        Assert.DoesNotContain("secretValue", error.ToString());
        Assert.DoesNotContain(TelegramSecret, error.ToString());
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"profile\":\"bridge\",\"profile\":\"other\"}]")]
    public void Malformed_JSON_and_duplicate_names_fail_closed(string invalid)
    {
        var env = EnvironmentFor();
        env[Variable] = invalid;
        Assert.Throws<InvalidOperationException>(() => Resolve(env));
        env[Variable] = new JsonArray(Destination(), Destination(alias: "WEEKLY")).ToJsonString();
        Assert.Throws<InvalidOperationException>(() => Resolve(env));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("-100123,*")]
    [InlineData("-1001230")]
    [InlineData("-100123,https://evil.example.test")]
    public void An_alias_or_an_inbound_bot_allowlist_alone_cannot_authorize_report_delivery(string? allowed)
    {
        var env = EnvironmentFor();
        env["TELEGRAM_ALLOWED_CHANNELS"] = "-100123";
        env["HERMES_REPORT_TELEGRAM_ALLOWED_CHATS"] = allowed;
        Assert.Throws<InvalidOperationException>(() => Resolve(env));
    }

    [Theory]
    [InlineData("http://server.example.test")]
    [InlineData("https://secretValue@server.example.test")]
    [InlineData("https://server.example.test/secretValue")]
    [InlineData("https://server.example.test/?token=secretValue")]
    [InlineData("https://server.example.test/#secretValue")]
    public void Report_server_origins_cannot_embed_credentials_or_private_paths(string server)
    {
        var env = EnvironmentFor(Destination("matrix"));
        env["HERMES_REPORT_MATRIX_URL"] = server;
        var error = Assert.Throws<InvalidOperationException>(() => Resolve(env));
        Assert.DoesNotContain("secretValue", error.ToString());
    }

    [Fact]
    public async Task Telegram_routes_a_report_to_the_approved_topic_without_an_inbound_chat()
    {
        using var transport = new Transport(Telegram);
        var env = EnvironmentFor();
        var outcome = await Send(env, transport);
        Assert.Equal(new ReportDeliveryResult(true, false, null), outcome);
        Assert.Equal(2, transport.Requests.Count);
        Assert.EndsWith("/getMe", transport.Requests[0].Url.AbsolutePath);
        var submission = transport.Requests[1];
        Assert.Equal("https://api.telegram.org/bot" + TelegramSecret + "/sendMessage", submission.Url.AbsoluteUri);
        Assert.Null(submission.Authorization);
        Assert.Equal(-100123, submission.Body.Number("chat_id"));
        Assert.Equal(9, submission.Body.Number("message_thread_id"));
        Assert.Equal(Private, submission.Body.Text("text"));
        Assert.True(submission.Body.Field("link_preview_options").True("is_disabled"));
    }

    [Fact]
    public async Task Discord_sends_a_new_message_with_mentions_and_embeds_disabled()
    {
        using var transport = new Transport(request => request.Method == HttpMethod.Get
            ? Json(new { bot = true, id = "505" }) : Json(new { id = "701", channel_id = "123" }));
        var result = await Send(EnvironmentFor(Destination("discord")), transport);
        Assert.True(result.Sent);
        Assert.Equal(2, transport.Requests.Count);
        var submission = transport.Requests[1];
        Assert.Equal("https://discord.com/api/v10/channels/123/messages", submission.Url.AbsoluteUri);
        Assert.Equal("Bot " + OtherSecret, submission.Authorization);
        Assert.Equal(Private, submission.Body.Text("content"));
        Assert.Empty(submission.Body.Field("allowed_mentions").Field("parse").EnumerateArray());
        Assert.Equal(4, submission.Body.Number("flags"));
        Assert.Equal(JsonValueKind.Undefined, submission.Body.Field("message_reference").ValueKind);
    }

    [Fact]
    public async Task Slack_uses_only_the_approved_workspace_bot_and_existing_thread_without_Socket_Mode()
    {
        using var transport = new Transport(request => request.Url.AbsolutePath.EndsWith("auth.test", StringComparison.Ordinal)
            ? Json(new { ok = true, team_id = "T1", user_id = "U2" })
            : Json(new { ok = true, channel = "C20", ts = "1728000123.123456", message = new { thread_ts = "1728000000.000123" } }));
        var result = await Send(EnvironmentFor(Destination("slack")), transport);
        Assert.True(result.Sent);
        Assert.Equal(2, transport.Requests.Count);
        var submission = transport.Requests[1];
        Assert.Equal("https://slack.com/api/chat.postMessage", submission.Url.AbsoluteUri);
        Assert.Equal("Bearer " + OtherSecret, submission.Authorization);
        Assert.Equal("C20", submission.Body.Text("channel"));
        Assert.Equal("1728000000.000123", submission.Body.Text("thread_ts"));
        Assert.Equal(Private, submission.Body.Text("text"));
        Assert.False(submission.Body.True("unfurl_links"));
    }

    [Fact]
    public async Task Matrix_verifies_the_encryption_state_before_a_new_notice()
    {
        using var transport = new Transport(request => request.Url.AbsolutePath switch
        {
            "/_matrix/client/v3/account/whoami" => Json(new { user_id = "@bot:example.test" }),
            var path when path.EndsWith("/state/m.room.encryption", StringComparison.Ordinal) =>
                new(HttpStatusCode.NotFound) { Content = new StringContent("""{"errcode":"M_NOT_FOUND"}""") },
            _ => Json(new { event_id = "$event" })
        });
        var result = await Send(EnvironmentFor(Destination("matrix")), transport);
        Assert.True(result.Sent);
        Assert.Equal(3, transport.Requests.Count);
        var submission = transport.Requests[2];
        Assert.Equal(HttpMethod.Put, submission.Method);
        Assert.StartsWith("https://matrix.example.test/_matrix/client/v3/rooms/%21room%3Aexample.test/send/m.room.message/",
            submission.Url.AbsoluteUri);
        Assert.Equal("Bearer " + OtherSecret, submission.Authorization);
        Assert.Equal("m.notice", submission.Body.Text("msgtype"));
        Assert.Equal(Private, submission.Body.Text("body"));
    }

    [Fact]
    public async Task An_encrypted_Matrix_room_is_refused_before_any_text_is_sent()
    {
        using var transport = new Transport(request => request.Url.AbsolutePath.EndsWith("whoami", StringComparison.Ordinal)
            ? Json(new { user_id = "@bot:example.test" }) : Json(new { algorithm = "m.megolm.v1.aes-sha2" }));
        var result = await Send(EnvironmentFor(Destination("matrix")), transport);
        Assert.False(result.Sent);
        Assert.False(result.Ambiguous);
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task Mattermost_preserves_the_channel_and_root_and_suppresses_mentions()
    {
        using var transport = new Transport(request => request.Method == HttpMethod.Get
            ? Json(new { id = MmAccount, username = "operator", is_bot = true })
            : Json(new { id = "post", channel_id = MmChannel, root_id = MmRoot }));
        var result = await Send(EnvironmentFor(Destination("mattermost")), transport);
        Assert.True(result.Sent);
        var submission = transport.Requests[1];
        Assert.Equal("https://mattermost.example.test/api/v4/posts", submission.Url.AbsoluteUri);
        Assert.Equal(Private, submission.Body.Text("message"));
        Assert.Equal(MmChannel, submission.Body.Text("channel_id"));
        Assert.Equal(MmRoot, submission.Body.Text("root_id"));
        Assert.True(submission.Body.Field("props").True("disable_mentions"));
    }

    [Fact]
    public async Task Swapped_alias_or_credential_in_the_report_is_rejected_before_authentication()
    {
        var env = EnvironmentFor();
        string pin = Resolve(env).Fingerprint;
        using var transport = new Transport(Telegram);
        var leaked = await Send(env, transport, pin, "text " + TelegramSecret);
        Assert.False(leaked.Sent);
        Assert.DoesNotContain(TelegramSecret, leaked.ToString());
        var changed = Destination();
        changed["chat"] = "-100124";
        env[Variable] = new JsonArray(changed).ToJsonString();
        env["HERMES_REPORT_TELEGRAM_ALLOWED_CHATS"] = "-100123,-100124";
        var result = await Send(env, transport, pin);
        Assert.False(result.Sent);
        Assert.False(result.Ambiguous);
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("allowlist")]
    [InlineData("token")]
    [InlineData("alias")]
    [InlineData("authenticated-user")]
    public async Task Revalidate_after_authentication_before_sending_sensitive_data(string change)
    {
        var env = EnvironmentFor();
        using var transport = new Transport(request =>
        {
            switch (change)
            {
                case "authenticated-user": return Json(new { ok = true, result = new { id = 900, is_bot = true } });
                case "allowlist": env.Remove("HERMES_REPORT_TELEGRAM_ALLOWED_CHATS"); break;
                case "token": env["HERMES_REPORT_TELEGRAM_TOKEN"] = "500:rotated"; break;
                case "alias": env[Variable] = "[]"; break;
            }
            return Telegram(request);
        });
        var result = await Send(env, transport);
        Assert.False(result.Sent);
        Assert.False(result.Ambiguous);
        var request = Assert.Single(transport.Requests);
        Assert.EndsWith("/getMe", request.Url.AbsolutePath);
        Assert.DoesNotContain(Private, request.Body.GetRawText());
    }

    [Theory]
    [InlineData("lost-response", true)]
    [InlineData("wrong-receipt", true)]
    [InlineData("http-500", true)]
    [InlineData("http-408", true)]
    [InlineData("invalid-json", true)]
    [InlineData("http-429", false)]
    [InlineData("http-403", false)]
    [InlineData("declined", false)]
    public async Task Never_retry_a_report_even_if_its_receipt_or_response_is_missing(string failure, bool ambiguous)
    {
        using var transport = new Transport(request => request.Url.AbsolutePath.EndsWith("getMe", StringComparison.Ordinal)
            ? Telegram(request) : failure switch
            {
                "lost-response" => throw new HttpRequestException(Private + TelegramSecret),
                "wrong-receipt" => Json(new { ok = true, result = new { chat = new { id = -100124 }, message_id = 1 } }),
                "invalid-json" => new(HttpStatusCode.OK) { Content = new StringContent(Private + TelegramSecret) },
                "declined" => Json(new { ok = false, description = Private + TelegramSecret }),
                _ => new((HttpStatusCode)int.Parse(failure[5..])) { Content = new StringContent(Private + TelegramSecret) }
            });
        var result = await Send(EnvironmentFor(), transport);
        Assert.False(result.Sent);
        Assert.Equal(ambiguous, result.Ambiguous);
        Assert.DoesNotContain(Private, result.ToString());
        Assert.DoesNotContain(TelegramSecret, result.ToString());
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task Revocation_between_chunks_stops_the_remaining_report_and_records_partial_delivery()
    {
        var env = EnvironmentFor();
        using var transport = new Transport(request =>
        {
            if (request.Url.AbsolutePath.EndsWith("sendMessage", StringComparison.Ordinal))
                env.Remove("HERMES_REPORT_TELEGRAM_ALLOWED_CHATS");
            return Telegram(request);
        });
        var result = await Send(env, transport, text: new string('a', 4500));
        Assert.False(result.Sent);
        Assert.True(result.Ambiguous);
        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal(4096, transport.Requests.Last().Body.Text("text")!.Length);
    }

    [Fact]
    public async Task Cancellation_before_dispatch_throws_but_an_inflight_cancellation_is_unconfirmed()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var env = EnvironmentFor();
        using var transport = new Transport(request =>
        {
            if (request.Url.AbsolutePath.EndsWith("getMe", StringComparison.Ordinal))
                return Telegram(request);
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        var result = await Send(env, transport, token: stop.Token);
        Assert.False(result.Sent);
        Assert.True(result.Ambiguous);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(env, transport, token: stop.Token));
        Assert.Equal(2, transport.Requests.Count);
    }
}
