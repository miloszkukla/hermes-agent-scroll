using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Speech;

namespace Hermes.Messaging.Tests;

public sealed class TelegramVoiceTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-message-voice-");
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly SpeechOptions Route = new("https://speech.example.test/v1", "fixture", "SPEECH_KEY");
    private const string Secret = "synthetic-transcription-key";
    private const string BotToken = "500:example";

    // Match the source project's test_spoken_wake_word_gate._voice_note
    // and OGG header marker. No recordings or live accounts are used.
    private static readonly byte[] Ogg = [.. "OggS"u8, .. Enumerable.Repeat((byte)1, 64)];

    private static Dictionary<string, string?> EnvironmentForVoice() => new()
    {
        ["TELEGRAM_BOT_TOKEN"] = BotToken,
        ["TELEGRAM_ALLOWED_USERS"] = "111",
        ["TELEGRAM_ALLOWED_CHANNELS"] = "-100",
        ["TELEGRAM_TRANSCRIBE_VOICE"] = "true",
        ["SPEECH_KEY"] = Secret
    };

    private static AdapterSettings Settings(Dictionary<string, string?>? env = null, SpeechOptions? route = null) =>
        Assert.Single(AdapterSettings.Load((env ?? EnvironmentForVoice()).GetValueOrDefault, route ?? Route));

    private static JsonElement Update(int id = 42, int sender = 111, int? group = null, string? caption = null,
        Action<JsonObject>? change = null)
    {
        var message = JsonSerializer.SerializeToNode(new
        {
            message_id = id, @from = new { id = sender, is_bot = false },
            chat = new { id = group ?? sender, type = group == null ? "private" : "supergroup" },
            is_topic_message = group != null, message_thread_id = group != null ? 9 : (int?)null,
            caption, voice = new { file_id = "v1", file_unique_id = "uv1", duration = 2, file_size = Ogg.Length }
        })!.AsObject();
        change?.Invoke(message);
        return JsonSerializer.SerializeToElement(new { update_id = id, message });
    }

    [Theory]
    [InlineData("TELEGRAM_TRANSCRIBE_VOICE", "sometimes")]
    [InlineData("SPEECH_KEY", null)]
    [InlineData("SPEECH_KEY", "bad\nkey")]
    [InlineData("TELEGRAM_ALLOWED_USERS", "*")]
    public void Voice_settings_are_checked_locally_without_echoing_secrets(string key, string? value)
    {
        var env = EnvironmentForVoice();
        env[key] = value;
        var error = Assert.Throws<InvalidOperationException>(() => Settings(env));
        Assert.DoesNotContain(BotToken, error.ToString());
        Assert.DoesNotContain(Secret, error.ToString());
    }

    [Fact]
    public void Opt_in_requires_a_valid_profile_route_and_never_uses_bot_credentials_for_speech()
    {
        var env = EnvironmentForVoice();
        Assert.Throws<InvalidOperationException>(() => AdapterSettings.Load(env.GetValueOrDefault));
        Assert.Throws<InvalidOperationException>(() => Settings(env, Route with { KeyVariable = "TELEGRAM_BOT_TOKEN" }));
        Assert.Throws<ArgumentException>(() => Settings(env, Route with { BaseUrl = "http://remote.test" }));
        Assert.NotNull(Settings(env, Route with { KeyVariable = null, BaseUrl = "http://localhost:9000" }).VoiceRoute);
        env.Remove("TELEGRAM_TRANSCRIBE_VOICE");
        Assert.Null(Settings(env).VoiceRoute);
        env["TELEGRAM_TRANSCRIBE_VOICE"] = "false";
        Assert.Null(Settings(env).VoiceRoute);
    }

    [Theory]
    [InlineData("intake", 0, 0, 0)]
    [InlineData("lookup", 1, 0, 0)]
    [InlineData("download", 1, 1, 0)]
    [InlineData("transcribed", 1, 1, 1)]
    public async Task Operator_pause_prevents_the_next_voice_step_without_losing_the_reply_route(
        string when, int lookups, int downloads, int transcriptions)
    {
        using var ledger = new MessageLedger(Database);
        var note = Update(group: -100, caption: "@ExampleBot confidential caption");
        using var platform = new TelegramHttp { Updates = [note, note] };
        using var provider = new SpeechHttp();
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        int creates = 0, replies = 0;
        bool IsPaused() => when switch
        {
            "lookup" => platform.Lookups > 0,
            "download" => platform.Downloads > 0,
            "transcribed" => provider.Calls > 0,
            _ => true
        };
        var run = MessagingHost.RunConfiguredAsync([Settings()], ledger, client, (_, _) => Task.FromResult("chat" + ++creates),
            (_, _, _) => Task.FromResult("answer" + ++replies), stop.Token, speech: speech, isPaused: IsPaused);
        try { await platform.Sent.Task.WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(lookups, platform.Lookups);
        Assert.Equal(downloads, platform.Downloads);
        Assert.Equal(transcriptions, provider.Calls);
        Assert.Equal(0, creates);
        Assert.Equal(0, replies);
        var result = Assert.Single(platform.Replies);
        Assert.Equal(MessagingHost.PausedReply, result.Text("text"));
        Assert.Equal(-100, result.Number("chat_id"));
        Assert.Equal(9, result.Number("message_thread_id"));
    }

    [Fact]
    public async Task Host_admits_and_transcribes_once_before_delivering_to_the_original_forum_topic()
    {
        using var ledger = new MessageLedger(Database);
        var note = Update(group: -100, caption: "@ExampleBot prepare notes");
        using var platform = new TelegramHttp { Updates = [Update(id: 39, sender: 112), Update(id: 40, group: -100), note, note] };
        using var provider = new SpeechHttp();
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var received = new List<IncomingMessage>();
        var logs = new List<string>();
        var run = MessagingHost.RunConfiguredAsync([Settings()], ledger, client, (_, _) => Task.FromResult("one"),
            (_, incoming, _) =>
            {
                received.Add(incoming);
                return Task.FromResult("reply to topic");
            }, stop.Token, logs.Add, speech: speech);
        try { await platform.Sent.Task.WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        var message = Assert.Single(received);
        Assert.Equal("prepare notes\n\nrecorded words", message.Text);
        Assert.Null(message.Voice);
        Assert.Equal("9", message.ThreadId);
        Assert.Equal("one", ledger.GetRoute(message.ScopeId));
        Assert.Equal(1, platform.Lookups);
        Assert.Equal(1, platform.Downloads);
        Assert.Equal(1, provider.Calls);
        var sent = Assert.Single(platform.Replies);
        Assert.Equal("reply to topic", sent.Text("text"));
        Assert.Equal(-100, sent.Number("chat_id"));
        Assert.Equal(9, sent.Number("message_thread_id"));
        Assert.Equal("https://speech.example.test/v1/audio/transcriptions", provider.Address);
        Assert.Equal("Bearer " + Secret, provider.Authorization);
        Assert.Equal("voice.ogg", provider.FileName);
        Assert.Equal("audio/ogg", provider.ContentType);
        Assert.Equal(Ogg, provider.Audio);
        Assert.DoesNotContain(BotToken, provider.Form);
        Assert.DoesNotContain("prepare notes", provider.Form);
        Assert.DoesNotContain("uv1", provider.Form);
        Assert.DoesNotContain("recorded words", string.Join('\n', logs));
        Assert.DoesNotContain(Secret, string.Join('\n', logs));
        Assert.DoesNotContain(BotToken, string.Join('\n', logs));
    }

    [Fact]
    public async Task Muted_voice_never_starts_download_transcription_or_chat_even_with_an_unmute_caption()
    {
        using var platform = new TelegramHttp();
        using var provider = new SpeechHttp();
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        var voice = adapter.Parse(Update(caption: "/unmute"))!;
        IncomingMessage Command(string id, string text) => voice with { EventId = id, Text = text, Voice = null };
        using (var ledger = new MessageLedger(Database))
        {
            var pump = NoModel(ledger, adapter);
            pump.Offer(Command("1", "/mute on"));
            pump.Offer(voice);
            pump.Offer(adapter.Parse(Update(id: 43))!);
        }
        using var reopened = new MessageLedger(Database);
        var resumed = NoModel(reopened, adapter);
        resumed.Offer(Command("2", "/unmute"));
        resumed.Offer(voice);
        await resumed.DrainAsync(Token);
        Assert.Equal(0, platform.Lookups);
        Assert.Equal(0, platform.Downloads);
        Assert.Equal(0, provider.Calls);
        Assert.Null(reopened.GetRoute(voice.ScopeId));
        Assert.Collection(platform.Replies,
            reply => Assert.StartsWith("Muted", reply.Text("text")),
            reply => Assert.StartsWith("Unmuted", reply.Text("text")));
    }

    [Fact]
    public async Task Unauthorized_unaddressed_disabled_and_nonvoice_media_do_not_trigger_getFile()
    {
        using var ledger = new MessageLedger(Database);
        using var platform = new TelegramHttp();
        using var provider = new SpeechHttp();
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        var pump = NoModel(ledger, adapter);
        var invalid = new[]
        {
            Update(sender: 222), Update(group: -101, caption: "@ExampleBot"), Update(group: -100),
            Update(group: -100, caption: "@ExampleBotX hello"), Update(change: m => m["from"]!["is_bot"] = true),
            Update(change: m => m["chat"]!["id"] = 777), Update(change: m => m["sender_chat"] = new JsonObject()),
            Update(change: m => m["via_bot"] = new JsonObject()), Update(change: m => m["text"] = "mixed"),
            Update(change: m => m["voice"]!["file_id"] = "https://other.invalid/private"),
            Update(change: m => m["voice"]!["file_size"] = TelegramVoice.MaxBytes + 1),
            Update(change: m => m["voice"]!["file_size"] = "many"),
            Update(change: m => m["voice"]!["file_unique_id"] = null),
            Update(change: m => { m["audio"] = m["voice"]!.DeepClone(); m.Remove("voice"); })
        };
        foreach (var update in invalid)
            if (adapter.Parse(update) is { } message)
                pump.Offer(message);
        var env = EnvironmentForVoice();
        env.Remove("TELEGRAM_TRANSCRIBE_VOICE");
        var disabled = new TelegramAdapter(Settings(env), client, speech);
        await disabled.IdentifyAsync(Token);
        Assert.Null(disabled.Parse(Update()));
        await pump.DrainAsync(Token);
        Assert.Equal(0, platform.Lookups);
        Assert.Equal(0, platform.Downloads);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(platform.Replies);
    }

    [Theory]
    [InlineData("sender")]
    [InlineData("channel")]
    [InlineData("disabled")]
    [InlineData("provider")]
    public async Task Pending_audio_cannot_bypass_changed_permissions_or_provider_after_restart(string change)
    {
        using var platform = new TelegramHttp();
        using var provider = new SpeechHttp();
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        var input = adapter.Parse(Update(group: -100, caption: "@ExampleBot"))!;
        using (var original = new MessageLedger(Database))
            NoModel(original, adapter).Offer(input);
        var env = EnvironmentForVoice();
        if (change == "sender") env["TELEGRAM_ALLOWED_USERS"] = "222";
        if (change == "channel") env["TELEGRAM_ALLOWED_CHANNELS"] = "-101";
        if (change == "disabled") env.Remove("TELEGRAM_TRANSCRIBE_VOICE");
        var route = change == "provider" ? Route with { BaseUrl = "https://other.example.test" } : Route;
        var current = new TelegramAdapter(Settings(env, route), client, speech);
        await current.IdentifyAsync(Token);
        using var resumed = new MessageLedger(Database);
        await NoModel(resumed, current).DrainAsync(Token);
        Assert.Equal(0, platform.Lookups);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(platform.Replies);
        Assert.Null(resumed.Take("telegram", "500"));
    }

    [Fact]
    public async Task Cancelling_an_inflight_transcription_does_not_repeat_the_upload_after_restart()
    {
        using var platform = new TelegramHttp();
        using var provider = new SpeechHttp { Problem = "pending" };
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        var input = adapter.Parse(Update())!;
        using (var original = new MessageLedger(Database))
        {
            var pump = NoModel(original, adapter);
            pump.Offer(input);
            var task = pump.DrainAsync(stop.Token);
            try { await provider.Pending.Task.WaitAsync(TimeSpan.FromSeconds(10), Token); }
            finally { await stop.CancelAsync(); }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        using var resumed = new MessageLedger(Database);
        Assert.Equal(1, resumed.Interrupted);
        Assert.False(resumed.Enqueue(input));
        Assert.Null(resumed.Take("telegram", "500"));
        Assert.Equal(1, platform.Downloads);
        Assert.Equal(1, provider.Calls);
        Assert.Empty(platform.Replies);
    }

    [Theory]
    [InlineData("/sethome")]
    [InlineData("/set-home")]
    [InlineData("/topic status")]
    [InlineData("/handoff pull")]
    [InlineData("@ExampleBot /handoff pull")]
    [InlineData("/handoff accept a1234567890123456789012345678901")]
    public async Task Transfer_controls_require_typed_text_without_a_voice_note(string command)
    {
        using var ledger = new MessageLedger(Database);
        using var platform = new TelegramHttp();
        using var provider = new SpeechHttp { Transcript = command };
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        Assert.Null(adapter.Parse(Update(caption: command)));
        Assert.Equal(0, platform.Lookups);
        int calls = 0;
        var pump = new MessagePump(ledger, adapter, (_, _) => throw new InvalidOperationException(),
            (_, _, _) => throw new InvalidOperationException(), transfer: (_, _) =>
            {
                calls++;
                return Task.FromResult<MessagingControlResult?>(null);
            });
        var input = adapter.Parse(Update())!;
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.Equal(0, calls);
        Assert.Equal(1, provider.Calls);
        Assert.Contains("send your message as text", Assert.Single(platform.Replies).Text("text"));
        Assert.Null(ledger.GetRoute(input.ScopeId));
    }

    [Fact]
    public async Task Queued_direct_note_keeps_its_route_and_transcribed_commands_cannot_reset_the_chat()
    {
        using var platform = new TelegramHttp();
        using var provider = new SpeechHttp { Transcript = "/new" };
        using var client = new HttpClient(platform);
        using var speech = new SpeechClient(provider, _ => Secret);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        var input = adapter.Parse(Update())!;
        Assert.Equal((input with { Voice = null, Text = "text message" }).ScopeId, input.ScopeId);
        using (var original = new MessageLedger(Database))
        {
            original.Bind(input.ScopeId, "existing");
            NoModel(original, adapter).Offer(input);
        }
        using var resumed = new MessageLedger(Database);
        var received = new List<(string, string)>();
        var pump = new MessagePump(resumed, adapter, (_, _) => throw new InvalidOperationException(),
            (session, message, _) =>
            {
                received.Add((session, message.Text));
                return Task.FromResult("processed");
            });
        await pump.DrainAsync(Token);
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.Equal([("existing", "/new")], received);
        Assert.Equal(1, platform.Lookups);
        Assert.Equal(1, provider.Calls);
        Assert.Equal("processed", Assert.Single(platform.Replies).Text("text"));
    }

    [Theory]
    [InlineData("https://remote.invalid/voice/file_1.oga")]
    [InlineData("voice/../private.oga")]
    [InlineData("voice/file_1.oga?other=1")]
    [InlineData("voice/%2e%2e.ogg")]
    [InlineData("documents/file_1.oga")]
    [InlineData("/server/500:example/voice/file_1.oga")]
    [InlineData("voice/file.exe")]
    public async Task Only_a_relative_Telegram_voice_file_can_be_downloaded(string path)
    {
        using var ledger = new MessageLedger(Database);
        using var platform = new TelegramHttp { Path = path };
        using var client = new HttpClient(platform);
        using var provider = new SpeechHttp();
        using var speech = new SpeechClient(provider, _ => Secret);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        var pump = NoModel(ledger, adapter);
        pump.Offer(adapter.Parse(Update())!);
        await pump.DrainAsync(Token);
        Assert.Equal(1, platform.Lookups);
        Assert.Equal(0, platform.Downloads);
        Assert.Equal(0, provider.Calls);
        Assert.Contains("send your message as text", Assert.Single(platform.Replies).Text("text")!);
    }

    [Theory]
    [InlineData("other-id", 0, 0)]
    [InlineData("large-file", 0, 0)]
    [InlineData("size-mismatch", 0, 0)]
    [InlineData("redirect", 1, 0)]
    [InlineData("short-body", 1, 0)]
    [InlineData("long-body", 1, 0)]
    [InlineData("chunked-short", 1, 0)]
    [InlineData("chunked-long", 1, 0)]
    [InlineData("bad-container", 1, 0)]
    [InlineData("provider-error", 1, 1)]
    [InlineData("no-speech", 1, 1)]
    public async Task Failed_notes_are_never_sent_to_the_model_or_retried_and_errors_are_redacted(
        string problem, int downloads, int calls)
    {
        using var ledger = new MessageLedger(Database);
        using var platform = new TelegramHttp { Problem = problem };
        using var client = new HttpClient(platform);
        using var provider = new SpeechHttp { Problem = problem };
        using var speech = new SpeechClient(provider, _ => Secret);
        var adapter = new TelegramAdapter(Settings(), client, speech);
        await adapter.IdentifyAsync(Token);
        var logs = new List<string>();
        var pump = NoModel(ledger, adapter, logs.Add);
        var input = adapter.Parse(Update())!;
        pump.Offer(input);
        await pump.DrainAsync(Token);
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.Equal(1, platform.Lookups);
        Assert.Equal(downloads, platform.Downloads);
        Assert.Equal(calls, provider.Calls);
        string error = Assert.Single(platform.Replies).Text("text")!;
        Assert.Contains("send your message as text", error);
        string exposed = error + string.Join('\n', logs);
        Assert.DoesNotContain(BotToken, exposed);
        Assert.DoesNotContain(Secret, exposed);
        Assert.DoesNotContain("private details", exposed);
        Assert.Null(ledger.GetRoute(input.ScopeId));
    }

    private static MessagePump NoModel(MessageLedger ledger, TelegramAdapter adapter, Action<string>? log = null) =>
        new(ledger, adapter, (_, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(), log);

    private sealed class Chunked(byte[] audio) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(audio, 0, audio.Length);
    }

    private sealed class TelegramHttp : HttpMessageHandler
    {
        internal TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Lookups { get; private set; }
        internal int Downloads { get; private set; }
        internal List<JsonElement> Replies { get; } = [];
        internal JsonElement[] Updates { get; init; } = [];
        internal string Path { get; init; } = "voice/file_1.oga";
        internal string? Problem { get; init; }
        private bool _polled;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("https://api.telegram.org", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            string path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                Downloads++;
                Assert.Equal("/file/bot500:example/voice/file_1.oga", path);
                if (Problem == "redirect")
                    return new HttpResponseMessage(HttpStatusCode.Redirect);
                byte[] audio = Problem switch
                {
                    "short-body" or "chunked-short" => Ogg[..^1],
                    "long-body" or "chunked-long" => [.. Ogg, 0],
                    "bad-container" => new byte[Ogg.Length],
                    _ => Ogg
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = Problem is "chunked-short" or "chunked-long" ? new Chunked(audio) : new ByteArrayContent(audio)
                };
            }
            var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(token));
            if (path == "/bot500:example/getMe")
                return new(HttpStatusCode.OK) { Content = new StringContent(Fixture.TelegramIdentity) };
            if (path == "/bot500:example/getUpdates")
            {
                if (_polled) await Task.Delay(Timeout.Infinite, token);
                _polled = true;
                return BridgeFixtures.Json(new { ok = true, result = Updates });
            }
            if (path == "/bot500:example/getFile")
            {
                Lookups++;
                Assert.Equal("v1", body.Text("file_id"));
                return BridgeFixtures.Json(new
                {
                    ok = true,
                    result = new
                    {
                        file_id = "v1", file_unique_id = Problem == "other-id" ? "uv2" : "uv1",
                        file_size = Problem == "large-file" ? TelegramVoice.MaxBytes + 1 :
                            Problem == "size-mismatch" ? Ogg.Length + 1 : Ogg.Length,
                        file_path = Path
                    }
                });
            }
            Assert.Equal("/bot500:example/sendMessage", path);
            Replies.Add(body);
            Sent.TrySetResult();
            return BridgeFixtures.Json(new { ok = true, result = new { } });
        }
    }

    private sealed class SpeechHttp : HttpMessageHandler
    {
        internal TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }
        internal string? Address { get; private set; }
        internal string? Authorization { get; private set; }
        internal string? FileName { get; private set; }
        internal string? ContentType { get; private set; }
        internal string? Form { get; private set; }
        internal byte[]? Audio { get; private set; }
        internal string? Problem { get; init; }
        internal string Transcript { get; init; } = "recorded words";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (Problem == "pending")
            {
                Pending.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            if (Problem == "provider-error")
                throw new HttpRequestException("private details " + Secret);
            Address = request.RequestUri!.AbsoluteUri;
            Authorization = request.Headers.Authorization?.ToString();
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var file = Assert.Single(form, part => part.Headers.ContentDisposition?.Name?.Trim('"') == "file");
            FileName = file.Headers.ContentDisposition!.FileName?.Trim('"');
            ContentType = file.Headers.ContentType!.MediaType;
            Audio = await file.ReadAsByteArrayAsync(token);
            Form = Encoding.UTF8.GetString(await form.ReadAsByteArrayAsync(token));
            return BridgeFixtures.Json(new { text = Problem == "no-speech" ? " " : Transcript });
        }
    }

    public void Dispose() => _home.Delete(true);
}
