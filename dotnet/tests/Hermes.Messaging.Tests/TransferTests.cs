using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hermes.Messaging.Tests;

public sealed partial class TransferTests : IDisposable
{
    private const string Operation = "a1234567890123456789012345678901";
    private const string Session = "b1234567890123456789012345678901";
    private const string Prior = "c1234567890123456789012345678901";
    private const string Next = "d1234567890123456789012345678901";
    private const string Note = "Private reviewed continuation";
    private const string Accept = "/handoff accept " + Operation;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesTransfers-");
    private readonly Dictionary<string, string?> _environment = new()
    {
        ["TELEGRAM_BOT_TOKEN"] = "500:synthetic",
        ["TELEGRAM_ALLOWED_USERS"] = "12, 13",
        ["TELEGRAM_ALLOWED_CHANNELS"] = "-100"
    };
    private readonly Transport _transport = new();
    private readonly HttpClient _http;
    private string Database => Path.Combine(_root.FullName, "messaging.db");
    private string? Read(string key) => _environment.GetValueOrDefault(key);
    private int _ordinary;

    public TransferTests() => _http = new(_transport);

    public void Dispose()
    {
        _http.Dispose();
        _root.Delete(true);
        Assert.Equal(0, _ordinary);
    }

    private async Task<TelegramAdapter> Bot()
    {
        var adapter = new TelegramAdapter(Assert.Single(AdapterSettings.Load(Read)), _http);
        await adapter.IdentifyAsync(Token);
        return adapter;
    }

    private static JsonElement Envelope(int id, string text, long? thread = null, long user = 12,
        Action<JsonObject>? change = null)
    {
        var message = new JsonObject
        {
            ["date"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["message_id"] = id, ["from"] = new JsonObject { ["id"] = user, ["is_bot"] = false },
            ["chat"] = new JsonObject { ["id"] = user, ["type"] = "private" }, ["text"] = text
        };
        if (thread != null)
        {
            message["is_topic_message"] = true;
            message["message_thread_id"] = thread;
        }
        change?.Invoke(message);
        return JsonSerializer.SerializeToElement(new { update_id = id, message });
    }

    private static IncomingMessage Input(TelegramAdapter bot, int id, string text, long? thread = null, long user = 12) =>
        Assert.IsType<IncomingMessage>(bot.Parse(Envelope(id, text, thread, user)));

    private MessagePump Pump(MessageLedger ledger, PlatformAdapter adapter, MessagingTransferHandler? transfer = null,
        Func<bool>? paused = null, Func<IncomingMessage, CancellationToken, Task<string>>? create = null, Action<string>? log = null)
    {
        Task<string> Unexpected()
        {
            Interlocked.Increment(ref _ordinary);
            throw new InvalidOperationException("Unexpected ordinary messaging dispatch.");
        }

        return new(ledger, adapter, create ?? ((_, _) => Unexpected()), (_, _, _) => Unexpected(),
            log, isPaused: paused, transfer: transfer);
    }

    private sealed class Transport : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<JsonElement> Sent = new();
        internal Func<JsonElement, HttpResponseMessage>? Override { get; set; }
        internal string[] Replies => Sent.Select(m => m.Text("text")!).ToArray();
        internal int Unexpected { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.telegram.org" && uri.AbsolutePath == "/bot500:synthetic/getMe")
                return Json(new { ok = true, result = new { id = 500, is_bot = true, username = "TransferBot",
                    has_topics_enabled = true, allows_users_to_create_topics = false } });
            if (uri.Host != "api.telegram.org" || uri.AbsolutePath != "/bot500:synthetic/sendMessage")
            {
                Unexpected++;
                throw new HttpRequestException("Unexpected platform API.");
            }
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Sent.Enqueue(body);
            if (Override != null) return Override(body);
            long? thread = body.Number("message_thread_id");
            return Json(new { ok = true, result = new { message_id = 90,
                chat = new { id = body.Number("chat_id"), type = "private" },
                is_topic_message = thread != null, message_thread_id = thread } });
        }

        internal static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    [Theory]
    [InlineData("/topic", "main private chat")]
    [InlineData("/topic status", "main private chat")]
    [InlineData("/topic help", "Each Telegram private topic")]
    [InlineData("/handoff", "/handoff pull")]
    public async Task PrivateInformationControlsNeedNoTransferOrProvider(string text, string expected)
    {
        var bot = await Bot();
        var input = Input(bot, 1, text);
        using var ledger = new MessageLedger(Database);
        int calls = 0;
        var pump = Pump(ledger, bot, (_, _) =>
        {
            calls++;
            return Task.FromResult<MessagingControlResult?>(null);
        });
        pump.Offer(input);
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.Contains(expected, Assert.Single(_transport.Replies));
        Assert.Equal(0, calls);
        Assert.Null(ledger.GetRoute(input.ScopeId));
        Assert.Equal(0, _transport.Unexpected);
    }

    [Fact]
    public async Task PrivateTopicStatusUsesGetMeCapabilitiesAndRepliesOnlyToThisThread()
    {
        var bot = await Bot();
        using var ledger = new MessageLedger(Database);
        var pump = Pump(ledger, bot, paused: () => true);
        pump.Offer(Input(bot, 1, "/topic@TransferBot status", 4));
        await pump.DrainAsync(Token);
        var reply = Assert.Single(_transport.Sent);
        Assert.Contains("separate private topic", reply.Text("text"));
        Assert.Contains("topic support · enabled", reply.Text("text"));
        Assert.Contains("User-created topics · disabled", reply.Text("text"));
        Assert.Equal(4, reply.Number("message_thread_id"));
        Assert.Equal(12, reply.Number("chat_id"));
        Assert.True(reply.Field("link_preview_options").True("is_disabled"));
        Assert.Equal(0, _transport.Unexpected);
    }

    [Theory]
    [InlineData("/sethome", null)]
    [InlineData("/set-home", 8L)]
    [InlineData("/sethome@TransferBot", 7L)]
    public async Task HomeRequestContainsStableAuthenticatedEventAndRecipientOnly(string text, long? thread)
    {
        var bot = await Bot();
        using var ledger = new MessageLedger(Database);
        var incoming = Input(bot, 12, text, thread);
        var calls = new List<MessagingTransfer>();
        bool current = false;
        var pump = Pump(ledger, bot, (request, _) =>
        {
            calls.Add(request);
            current = request.IsCurrent();
            return Task.FromResult<MessagingControlResult?>(new("Review requested."));
        });
        pump.Offer(incoming);
        pump.Offer(incoming);
        await pump.DrainAsync(Token);
        var item = Assert.Single(calls);
        Assert.True(current);
        Assert.False(item.IsCurrent());
        Assert.False(item.TryPublish(Operation, Session, "Late reply"));
        Assert.False(item.TryDisclose(Note));
        Assert.Equal(TransferAction.RequestHome, item.Action);
        Assert.Empty(item.Argument);
        Assert.Null(item.SessionId);
        Assert.Equal(0, item.RouteRevision);
        Assert.Equal(incoming.Receipt, item.ActionId);
        Assert.Equal(incoming.TransferSentAt, item.SentAtUnixSeconds);
        Assert.True(item.SentAtUnixSeconds > 0);
        Assert.Equal(incoming.ScopeId, item.Recipient.ScopeId);
        Assert.Equal(new TelegramRecipient("500", "12", "12", incoming.ThreadId), item.Recipient);
        Assert.True(item.Recipient.Permitted(Read));
        Assert.DoesNotContain("500", item.Recipient.ToString());
        Assert.Equal("Review requested.", Assert.Single(_transport.Replies));
        Assert.Null(ledger.GetRoute(incoming.ScopeId));
    }

    [Theory]
    [InlineData("/handoff accept")]
    [InlineData("/handoff accept A1234567890123456789012345678901")]
    [InlineData("/handoff accept a123")]
    [InlineData("/handoff accept " + Operation + " other")]
    [InlineData("/handoff  pull")]
    [InlineData("/handoff\u200B pull")]
    [InlineData("/HANDOFF PULL")]
    [InlineData("/hand\u200Boff pull")]
    [InlineData("/ set-home")]
    [InlineData("/sethome 12")]
    [InlineData("/set-home --yes")]
    [InlineData("/topic off")]
    [InlineData("/topic " + Operation)]
    [InlineData("!handoff pull")]
    [InlineData("!sethome")]
    public async Task MalformedUnsupportedAndAmbiguousFormsNeverBecomePromptsOrActions(string text)
    {
        var bot = await Bot();
        using var ledger = new MessageLedger(Database);
        int calls = 0;
        var pump = Pump(ledger, bot, (_, _) =>
        {
            calls++;
            return Task.FromResult<MessagingControlResult?>(null);
        });
        pump.Offer(Input(bot, 1, text));
        await pump.DrainAsync(Token);
        Assert.Equal(0, calls);
        var reply = Assert.Single(_transport.Replies);
        Assert.DoesNotContain(Operation, reply);
        Assert.Contains("/handoff pull", reply);
    }

    [Theory]
    [InlineData("forward_origin")]
    [InlineData("forward_date")]
    [InlineData("forward_from")]
    [InlineData("forward_from_chat")]
    [InlineData("forward_sender_name")]
    [InlineData("is_automatic_forward")]
    [InlineData("business_connection_id")]
    [InlineData("sender_business_bot")]
    [InlineData("via_bot")]
    [InlineData("sender_chat")]
    [InlineData("direct_messages_topic")]
    [InlineData("is_from_offline")]
    [InlineData("caption")]
    [InlineData("voice")]
    [InlineData("audio")]
    [InlineData("video_note")]
    public async Task ForwardedOrAutomatedCommandsAreRejectedBeforeAdmission(string property)
    {
        var bot = await Bot();
        Assert.Null(bot.Parse(Envelope(1, "/sethome", change: m => m[property] = true)));
        Assert.Null(bot.Parse(Envelope(2, "/handoff pull", 7, change: m => m[property] = true)));
        Assert.Null(bot.Parse(Envelope(3, Accept, change: m => m[property] = true)));
        Assert.Empty(_transport.Sent);
    }

    [Theory]
    [InlineData("/sethome")]
    [InlineData("/set-home")]
    [InlineData("/handoff pull")]
    [InlineData(Accept)]
    public async Task ActionableControlsRequireARecentAuthenticatedMessageDate(string action)
    {
        var bot = await Bot();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Null(bot.Parse(Envelope(1, action, change: m => m.Remove("date"))));
        Assert.Null(bot.Parse(Envelope(2, action, change: m => m["date"] = now.ToString())));
        Assert.Null(bot.Parse(Envelope(3, action, change: m => m["date"] = now - 121)));
        Assert.Null(bot.Parse(Envelope(4, action, change: m => m["date"] = now + 60)));
        Assert.NotNull(bot.Parse(Envelope(5, "/topic status", change: m => m.Remove("date"))));
    }

    [Fact]
    public async Task AmbiguousTelegramEnvelopesCannotFallBackToTheRootDm()
    {
        var bot = await Bot();
        Assert.Null(bot.Parse(Envelope(1, "/topic", change: m => m["is_topic_message"] = true)));
        Assert.Null(bot.Parse(Envelope(2, "/topic", change: m => m["message_thread_id"] = 4)));
        Assert.Null(bot.Parse(Envelope(3, "/topic", 0)));
        Assert.Null(bot.Parse(Envelope(4, "/topic", (long)int.MaxValue + 1)));
        Assert.Null(bot.Parse(Envelope(5, "/topic", 4, change: m => m["is_topic_message"] = false)));
        Assert.Null(bot.Parse(Envelope(6, "/topic", 4, change: m => m["message_thread_id"] = "4")));
        Assert.Null(bot.Parse(Envelope(7, "/topic", change: m => m["chat"]!["id"] = 13)));
        Assert.Null(bot.Parse(Envelope(8, "/topic", change: m => m["from"]!["is_bot"] = true)));
        Assert.Null(bot.Parse(Envelope(9, "/handoff pull\n/stop")));
        Assert.Null(bot.Parse(Envelope(10, "/sethome@OtherBot")));
        Assert.Null(bot.Parse(Envelope(11, "/sethome\t12")));
        Assert.Null(bot.Parse(Envelope(12, "hello", change: m => m["message_thread_id"] = 13)));
        Assert.Null(bot.Parse(Envelope(13, "@OtherBot " + Accept)));
        var duplicate = JsonElement.Parse("""
            {"message":{"message_id":1,"chat":{"type":"private","id":13,"id":12},
             "from":{"id":12,"is_bot":false},"text":"/sethome"}}
            """);
        Assert.Null(bot.Parse(duplicate));
    }
}
