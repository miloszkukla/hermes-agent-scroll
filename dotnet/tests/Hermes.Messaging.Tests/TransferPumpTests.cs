using System.Net;
using System.Text.Json;

namespace Hermes.Messaging.Tests;

public sealed partial class TransferTests
{
    [Fact]
    public async Task PullDisclosesOnlyInsideCurrentClaimAndNeverQueuesPrivateText()
    {
        var bot = await Bot();
        var input = Input(bot, 1, "/handoff pull", 5);
        var attempts = new List<bool>();
        MessagingTransfer? saved = null;
        using (var ledger = new MessageLedger(Database))
        {
            ledger.Bind(input.ScopeId, Prior);
            var pump = Pump(ledger, bot, (request, _) =>
            {
                saved = request;
                attempts.Add(request.TryPublish(Operation, Session, "Accepted"));
                attempts.Add(request.TryDisclose(new string('x', 3501)));
                attempts.Add(request.TryDisclose("500:synthetic"));
                attempts.Add(request.TryDisclose(Note));
                attempts.Add(request.TryDisclose(Note));
                attempts.Add(request.IsCurrent());
                return Task.FromResult<MessagingControlResult?>(null);
            });
            pump.Offer(input);
            pump.Offer(input);
            await pump.DrainAsync(Token);
            Assert.NotNull(saved);
            Assert.Equal(TransferAction.Pull, saved.Action);
            Assert.Equal(Prior, saved.SessionId);
            Assert.Equal(ledger.JournalId, saved.JournalId);
            Assert.Equal(1, saved.RouteRevision);
            Assert.False(saved.IsCurrent());
            Assert.False(saved.TryDisclose(Note));
            Assert.Equal([false, false, false, true, false, false], attempts);
            Assert.Equal(Prior, ledger.GetRoute(input.ScopeId));
        }
        var body = Assert.Single(_transport.Sent);
        Assert.Equal(Note, body.Text("text"));
        Assert.Equal(5, body.Number("message_thread_id"));
        Assert.True(body.True("protect_content"));
        Assert.True(body.Field("link_preview_options").True("is_disabled"));
        AssertScrubbed("sent");
        Assert.DoesNotContain(Note, System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Database, Token)));
    }

    [Theory]
    [InlineData("/handoff pull")]
    [InlineData("/sethome")]
    [InlineData(Accept)]
    public async Task ReturningAnOrdinaryControlResultCannotDiscloseOrSelectAConversation(string command)
    {
        var bot = await Bot();
        var input = Input(bot, 1, command);
        using var ledger = new MessageLedger(Database);
        var pump = Pump(ledger, bot, (_, _) =>
            Task.FromResult<MessagingControlResult?>(new(Note, command == "/handoff pull" ? null : Session)));
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.Null(ledger.GetRoute(input.ScopeId));
        Assert.Equal(TransferControl.Unavailable, Assert.Single(_transport.Replies));
    }

    [Fact]
    public async Task OnlyOneExactPublicationCanSelectTheNewConversation()
    {
        var bot = await Bot();
        var input = Input(bot, 1, Accept);
        using var ledger = new MessageLedger(Database);
        var attempts = new List<bool>();
        MessagingTransfer? saved = null;
        var pump = Pump(ledger, bot, (request, _) =>
        {
            saved = request;
            attempts.Add(request.TryDisclose(Note));
            attempts.Add(request.TryPublish(Next, Session, "Wrong operation"));
            attempts.Add(request.TryPublish(Operation, "invalid", "Wrong session"));
            attempts.Add(request.TryPublish(Operation, Session, "Confirmed"));
            attempts.Add(request.TryPublish(Operation, Next, "Wrong session"));
            return Task.FromResult<MessagingControlResult?>(null);
        });
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.NotNull(saved);
        Assert.Equal(TransferAction.Accept, saved.Action);
        Assert.Equal(Operation, saved.Argument);
        Assert.Equal([false, false, false, true, false], attempts);
        Assert.Equal("Confirmed", Assert.Single(_transport.Replies));
        Assert.Equal(Session, ledger.GetRoute(input.ScopeId));
        Assert.Equal(Session, ledger.PublishedSession(input.ScopeId, Operation));
        Assert.False(saved.TryPublish(Operation, Next, "Late"));
        Assert.Null(saved.PublishedSession(Operation));
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("revoked")]
    [InlineData("wildcard")]
    [InlineData("rotated")]
    [InlineData("wrong-bot")]
    [InlineData("reselected")]
    public async Task ChangedAuthorityOrSelectionCannotWinAgainstTheCurrentRecipient(string change)
    {
        var bot = await Bot();
        var input = Input(bot, 1, Accept);
        using var ledger = new MessageLedger(Database);
        ledger.Bind(input.ScopeId, Prior);
        bool paused = false;
        bool? published = null;
        var pump = Pump(ledger, bot, (request, _) =>
        {
            switch (change)
            {
                case "paused": paused = true; break;
                case "revoked": _environment["TELEGRAM_ALLOWED_USERS"] = "13"; break;
                case "wildcard": _environment["TELEGRAM_ALLOWED_USERS"] = "12,*"; break;
                case "rotated": _environment["TELEGRAM_BOT_TOKEN"] = "500:rotated"; break;
                case "wrong-bot": _environment["TELEGRAM_BOT_TOKEN"] = "501:synthetic"; break;
                case "reselected":
                    ledger.Bind(input.ScopeId, Next);
                    ledger.Bind(input.ScopeId, Prior);
                    break;
            }
            published = request.TryPublish(Operation, Session, "Accepted");
            return Task.FromResult<MessagingControlResult?>(null);
        }, () => paused);
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.False(published);
        Assert.Empty(_transport.Sent);
        Assert.Equal(Prior, ledger.GetRoute(input.ScopeId));
        Assert.Null(ledger.PublishedSession(input.ScopeId, Operation));
    }

    [Theory]
    [InlineData("/new")]
    [InlineData("/stop")]
    public async Task StopAndResetWithdrawTheClaimEvenIfItsHandlerIgnoresCancellation(string command)
    {
        var bot = await Bot();
        var input = Input(bot, 1, Accept);
        using var ledger = new MessageLedger(Database);
        ledger.Bind(input.ScopeId, Prior);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? published = null;
        var pump = Pump(ledger, bot, async (request, _) =>
        {
            entered.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            published = request.TryPublish(Operation, Session, "Stale publication");
            return null;
        }, create: (_, _) => Task.FromResult(Next));
        pump.Offer(input);
        var running = pump.DrainAsync(Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        pump.Offer(Input(bot, 2, command));
        resume.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.False(published);
        Assert.Equal(command == "/new" ? Next : Prior, ledger.GetRoute(input.ScopeId));
        Assert.Null(ledger.PublishedSession(input.ScopeId, Operation));
        Assert.DoesNotContain("Stale publication", _transport.Replies);
    }

    [Fact]
    public async Task PausedAtAdmissionStaysWithheldEvenIfResumedBeforeDispatch()
    {
        var bot = await Bot();
        bool paused = true;
        int calls = 0;
        using var ledger = new MessageLedger(Database);
        var pump = Pump(ledger, bot, (_, _) =>
        {
            calls++;
            return Task.FromResult<MessagingControlResult?>(null);
        }, () => paused);
        pump.Offer(Input(bot, 1, "/handoff pull"));
        paused = false;
        await pump.DrainAsync(Token);
        Assert.Equal(0, calls);
        Assert.Equal(MessagingHost.PausedReply, Assert.Single(_transport.Replies));
    }

    [Fact]
    public async Task RevocationAfterAdmissionAndForgedActionsStaySilent()
    {
        var bot = await Bot();
        int calls = 0;
        using var ledger = new MessageLedger(Database);
        var pump = Pump(ledger, bot, (_, _) =>
        {
            calls++;
            return Task.FromResult<MessagingControlResult?>(null);
        });
        pump.Offer(Input(bot, 1, "/handoff pull"));
        _environment["TELEGRAM_ALLOWED_USERS"] = "13";
        await pump.DrainAsync(Token);
        _environment["TELEGRAM_ALLOWED_USERS"] = "12";
        pump.Offer(Input(bot, 2, "/topic") with { Text = Accept });
        pump.Offer(Input(bot, 3, Accept) with { ThreadId = "8" });
        pump.Offer(Input(bot, 4, "/handoff pull") with { TransferProof = null });
        pump.Offer(Input(bot, 5, Accept, user: 47));
        await pump.DrainAsync(Token);
        Assert.Equal(0, calls);
        Assert.Empty(_transport.Sent);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("revoke")]
    [InlineData("change")]
    [InlineData("throw")]
    [InlineData("commit-failed")]
    public async Task FinalDisclosureRechecksAuthorityAndNeverReplaysFailures(string change)
    {
        var bot = await Bot();
        var input = Input(bot, 1, "/handoff pull");
        var logs = new List<string>();
        bool? disclosed = null;
        using (var ledger = new MessageLedger(Database))
        {
            bool paused = false;
            var pump = Pump(ledger, bot, (request, _) =>
            {
                disclosed = request.TryDisclose(Note);
                switch (change)
                {
                    case "pause": paused = true; break;
                    case "revoke": _environment["TELEGRAM_ALLOWED_USERS"] = "13"; break;
                    case "change": ledger.Bind(input.ScopeId, Next); break;
                    case "throw": throw new InvalidOperationException(Note);
                    case "commit-failed": return Task.FromResult<MessagingControlResult?>(new("Review again"));
                }
                return Task.FromResult<MessagingControlResult?>(null);
            }, () => paused, log: logs.Add);
            pump.Offer(input);
            await pump.DrainAsync(Token);
        }
        Assert.True(disclosed);
        Assert.DoesNotContain(Note, string.Join(" ", logs));
        Assert.Empty(_transport.Sent);
        using var reopened = new MessageLedger(Database);
        Assert.False(reopened.Enqueue(input));
        Assert.Null(reopened.Take("telegram", "500"));
    }

    [Theory]
    [InlineData("rate-limit")]
    [InlineData("network")]
    [InlineData("wrong-destination")]
    [InlineData("wrong-topic")]
    public async Task UncertainDeliveryIsAttemptedOnlyOnceAndDiagnosticsAreContentFree(string mode)
    {
        var bot = await Bot();
        _transport.Override = _ => mode switch
        {
            "rate-limit" => new(HttpStatusCode.TooManyRequests),
            "network" => throw new HttpRequestException(Note),
            "wrong-topic" => Transport.Json(new { ok = true, result = new { message_id = 7,
                chat = new { id = 12, type = "private" }, is_topic_message = true, message_thread_id = 4 } }),
            _ => Transport.Json(new { ok = true, result = new { message_id = 7, chat = new { id = 13, type = "private" } } })
        };
        var logs = new List<string>();
        var input = Input(bot, 1, "/handoff pull");
        using (var ledger = new MessageLedger(Database))
        {
            var pump = Pump(ledger, bot, (request, _) =>
            {
                request.TryDisclose(Note);
                return Task.FromResult<MessagingControlResult?>(null);
            }, log: logs.Add);
            pump.Offer(input);
            await pump.DrainAsync(Token);
            pump.Offer(input);
            await pump.DrainAsync(Token);
        }
        Assert.Equal(Note, Assert.Single(_transport.Replies));
        var diagnostic = Assert.Single(logs);
        Assert.DoesNotContain(Note, diagnostic);
        Assert.DoesNotContain("500:synthetic", diagnostic);
        AssertScrubbed("unknown");
    }

    [Fact]
    public async Task AuthorizedGroupsAndOtherAdaptersGetOnlyAnUnsupportedNotice()
    {
        var bot = await Bot();
        int calls = 0;
        Task<MessagingControlResult?> Unexpected(MessagingTransfer request, CancellationToken token)
        {
            calls++;
            return Task.FromResult<MessagingControlResult?>(new(Note));
        }
        using var ledger = new MessageLedger(Database);
        var group = bot.Parse(Envelope(1, "/handoff@TransferBot pull", change: m =>
        {
            m["chat"]!["id"] = -100;
            m["chat"]!["type"] = "supergroup";
        }));
        var telegram = Pump(ledger, bot, Unexpected);
        telegram.Offer(Assert.IsType<IncomingMessage>(group));
        await telegram.DrainAsync(Token);
        Assert.Equal(TransferControl.Unsupported, Assert.Single(_transport.Replies));

        var http = new FixtureHttp(Fixture.SlackIdentity, Fixture.Success);
        using var client = new HttpClient(http);
        var slack = new SlackAdapter(Fixture.Settings("slack", "U123"), client);
        await slack.IdentifyAsync(Token);
        var other = Pump(ledger, slack, Unexpected);
        var dm = slack.Parse(JsonElement.Parse("""
            {"team_id":"T123","event":{"type":"message","channel":"D1","channel_type":"im",
             "user":"U123","text":"/handoff pull","ts":"123.1"}}
            """));
        other.Offer(Assert.IsType<IncomingMessage>(dm));
        await other.DrainAsync(Token);
        Assert.Equal(TransferControl.Unsupported, http.Requests.Last().Body.Text("text"));
        Assert.Equal(0, calls);
    }
}
