using Microsoft.Data.Sqlite;

namespace Hermes.Messaging.Tests;

public sealed partial class ChatControlTests
{
    [Theory]
    [InlineData("/title", MessagingCommand.Title, "")]
    [InlineData("!TITLE New   Year", MessagingCommand.Title, "New Year")]
    [InlineData("/new 2027 budget", MessagingCommand.New, "2027 budget")]
    [InlineData("!reset Another", MessagingCommand.New, "Another")]
    [InlineData("!branch", MessagingCommand.Branch, "")]
    [InlineData("/branch --here", MessagingCommand.Branch, "")]
    [InlineData("!fork --here Draft #2", MessagingCommand.Branch, "Draft #2")]
    [InlineData("/resume", MessagingCommand.Resume, "")]
    [InlineData("!sessions full", MessagingCommand.Resume, "full")]
    [InlineData("/session 2", MessagingCommand.Resume, "2")]
    [InlineData("!switch Research", MessagingCommand.Resume, "Research")]
    public void ConversationCommandsAreLocalAndPreserveDisplayNames(string text, MessagingCommand kind, string value)
    {
        var route = ChatControl.Read(Input("1", text), out var request);
        Assert.Equal(kind == MessagingCommand.New ? ChatControl.Reset : ChatControl.Control, route);
        Assert.Equal(new MessagingControl(kind, value), request);
    }

    [Theory]
    [InlineData("/new --override")]
    [InlineData("/title @everyone")]
    [InlineData("/title text\u202eabc")]
    [InlineData("/title text\U000e0001abc")]
    [InlineData("/branch --thread")]
    [InlineData("/new <@123>")]
    [InlineData("/reset test\n/new")]
    [InlineData("/resume\nother")]
    public void UnsafeNamesCannotStartAResetOrReachTheModel(string text)
    {
        Assert.Equal(ChatControl.Invalid, ChatControl.Read(Input("1", text), out var request));
        Assert.Null(request);
        Assert.Equal(ChatControl.Invalid, ChatControl.Read(Input("2", "/title " + new string('x', 101))));
    }

    [Fact]
    public async Task SelectionListingAndSearchStayInsideTheCommittedRouteAfterRestart()
    {
        var inbound = Input("1", "/title Café notes");
        string first = Guid.NewGuid().ToString("N"), second = Guid.NewGuid().ToString("N");
        string anonymous = Guid.NewGuid().ToString("N");
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var adapter = await Bot(http);
        var selected = new List<string>();
        var calls = new List<string>();
        MessagePump Open(MessageLedger ledger) => new(ledger, adapter, (_, _) => Task.FromResult(anonymous),
            (id, _, _) =>
            {
                calls.Add(id);
                return Task.FromResult("answered");
            }, control: (id, _, action, _) =>
            {
                if (action.Command == MessagingCommand.Resume) selected.Add(action.Argument);
                return Task.FromResult(action.Command switch
                {
                    MessagingCommand.Title => new MessagingControlResult("named", id ?? first),
                    MessagingCommand.Branch => new MessagingControlResult("branched", second),
                    MessagingCommand.Resume => new MessagingControlResult("resumed", action.Argument),
                    _ => throw new InvalidOperationException()
                });
            });
        using (var ledger = new MessageLedger(Database))
        {
            var pump = Open(ledger);
            pump.Offer(inbound);
            pump.Offer(Input("2", "/fork --here Option B"));
            pump.Offer(Input("3", "/reset"));
            await pump.DrainAsync(Token);
            Assert.Equal("named", (await transport.Next()).Text);
            Assert.Equal("branched", (await transport.Next()).Text);
            Assert.Equal("Started a new chat.", (await transport.Next()).Text);
            Assert.Equal(anonymous, ledger.GetRoute(inbound.ScopeId));
        }

        using var restarted = new MessageLedger(Database);
        var reopened = Open(restarted);
        int next = 10;
        async Task<string> ReplyTo(string text)
        {
            reopened.Offer(Input((next++).ToString(), text));
            await reopened.DrainAsync(Token);
            var reply = await transport.Next();
            Assert.Equal(-100, reply.Chat);
            Assert.Equal(7, reply.Thread);
            return reply.Text;
        }
        reopened.Offer(inbound);
        var page = await ReplyTo("/sessions");
        Assert.Contains("Current · Untitled chat", page);
        Assert.Contains("1. Option B", page);
        Assert.Contains("2. Café notes", page);
        var search = await ReplyTo("/resume search CAFÉ");
        Assert.Contains(first, search);
        Assert.DoesNotContain("1. ", search);
        Assert.DoesNotContain("Option B", search);
        Assert.Equal("resumed", await ReplyTo("/switch 1"));
        Assert.Contains("Option B", await ReplyTo("/title"));
        Assert.DoesNotContain(anonymous, await ReplyTo("/resume"));
        Assert.Contains("1. Untitled chat", await ReplyTo("/resume full"));
        Assert.Equal("resumed", await ReplyTo("/resume full 1"));
        Assert.Equal("resumed", await ReplyTo("/session \"café notes\""));
        Assert.Equal("resumed", await ReplyTo("/resume " + second));
        Assert.Empty(calls);
        Assert.Equal([second, anonymous, first, second], selected);
        Assert.Equal("answered", await ReplyTo("continue here"));
        Assert.Equal([second], calls);
        Assert.False(transport.HasMore);
    }

    [Fact]
    public async Task AGuessedIdOrTitleCannotCrossTheSenderThreadChannelPlatformOrBotBoundary()
    {
        using var ledger = new MessageLedger(Database);
        var source = Input("1", "/title Research");
        string privateId = Guid.NewGuid().ToString("N");
        ledger.Bind(source.ScopeId, privateId, title: "Research");
        foreach (var other in new[]
        {
            source with { SenderId = "34" }, source with { ThreadId = "8" }, source with { ChatId = "-101" },
            source with { Platform = "discord" }, source with { BotId = "501" }
        })
        {
            foreach (var argument in new[] { "", "full", "1", privateId, "Research", "search Research", "all", "--cross-room Research" })
            {
                var (target, reply) = ledger.Resume(other.ScopeId, null, argument);
                Assert.Null(target);
                Assert.NotNull(reply);
                Assert.DoesNotContain("Research", reply);
                Assert.DoesNotContain(privateId, reply);
            }
        }

        using var transport = new Capture();
        using var http = new HttpClient(transport);
        int requests = 0;
        var pump = new MessagePump(ledger, await Bot(http), Start,
            (_, _, _) => Task.FromResult((++requests).ToString()), control: (_, _, _, _) =>
                Task.FromResult(new MessagingControlResult((++requests).ToString())));
        pump.Offer(Input("2", "/resume " + privateId, sender: "34"));
        pump.Offer(Input("3", "/resume --all", sender: "34"));
        pump.Offer(Input("4", "/switch Research", thread: "8"));
        pump.Offer(Input("5", "/resume Research", chat: "-101"));
        pump.Offer(Input("6", "/resume") with { Mentioned = false });
        await pump.DrainAsync(Token);
        Assert.Equal(0, requests);
        for (int i = 0; i < 4; i++)
            Assert.DoesNotContain(privateId, (await transport.Next()).Text);
        Assert.False(transport.HasMore);
    }

    [Fact]
    public async Task ResetDuringProviderStartupIsAdmittedEvenBeforeTheProviderReturnsItsTask()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var old = Input("1", "question");
        ledger.Bind(old.ScopeId, "source");
        bool stopped = false;
        MessagePump? pump = null;
        pump = new MessagePump(ledger, await Bot(http), Start, (_, _, token) =>
        {
            pump!.Offer(Input("2", "/new"));
            stopped = token.IsCancellationRequested;
            return Task.FromResult("late result");
        });
        pump.Offer(old);
        await pump.DrainAsync(Token);
        Assert.True(stopped);
        Assert.Equal("Started a new chat.", (await transport.Next()).Text);
        Assert.False(transport.HasMore);
        Assert.Equal("chat-" + old.ScopeId, ledger.GetRoute(old.ScopeId));
    }

    [Fact]
    public async Task NamedResetStopsOnlyTheActiveGenerationAndCannotBeReplayedAgainstItsReplacement()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var old = Input("10", "old");
        var reset = Input("15", "/new Replacement");
        ledger.Bind(old.ScopeId, "source", title: "Original");
        var firstStarted = Signal();
        var nextStarted = Signal();
        var releaseFirst = Signal();
        var releaseNext = Signal();
        var firstStopped = Signal();
        var nextStopped = Signal();
        int calls = 0;
        var pump = new MessagePump(ledger, await Bot(http), Start, async (id, message, token) =>
        {
            Interlocked.Increment(ref calls);
            if (message.Text == "old")
            {
                using var callback = token.Register(() => firstStopped.TrySetResult());
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(Limit, Token);
                return "stale";
            }
            if (message.Text == "fresh")
            {
                using var callback = token.Register(() => nextStopped.TrySetResult());
                nextStarted.TrySetResult();
                await releaseNext.Task.WaitAsync(Limit, Token);
            }
            return id + " " + message.Text;
        }, control: (id, _, action, _) =>
        {
            Assert.Equal("source", id);
            Assert.Equal(new MessagingControl(MessagingCommand.New, "Replacement"), action);
            return Task.FromResult(new MessagingControlResult("reset", "replacement", Model: MessagingModelSelection.Reset));
        });
        pump.Offer(old);
        var first = pump.DrainAsync(Token);
        await firstStarted.Task.WaitAsync(Limit, Token);
        pump.Offer(Input("11", "earlier queued message"));
        pump.Offer(Input("12", "/new Test", sender: "99"));
        pump.Offer(Input("13", "/new --bad"));
        pump.Offer(Input("14", "/new") with { Mentioned = false });
        Assert.False(firstStopped.Task.IsCompleted);
        pump.Offer(reset);
        await firstStopped.Task.WaitAsync(Limit, Token);
        pump.Offer(Input("16", "fresh"));
        var next = pump.DrainAsync(Token);
        await nextStarted.Task.WaitAsync(Limit, Token);
        Assert.Equal("reset", (await transport.Next()).Text);
        pump.Offer(reset);
        pump.Offer(Input("17", "follow-up"));
        releaseFirst.TrySetResult();
        await first.WaitAsync(Limit, Token);
        Assert.Equal(2, calls);
        Assert.False(transport.HasMore);
        Assert.False(nextStopped.Task.IsCompleted);
        releaseNext.TrySetResult();
        await next.WaitAsync(Limit, Token);
        Assert.Equal("replacement fresh", (await transport.Next()).Text);
        Assert.Equal("replacement follow-up", (await transport.Next()).Text);
        Assert.Equal(3, calls);
        Assert.Equal("replacement", ledger.GetRoute(old.ScopeId));
        Assert.Equal("source", ledger.Resume(old.ScopeId, "replacement", "Original").Target);
        Assert.False(transport.HasMore);
    }

    [Fact]
    public async Task RevocationOrAConflictingResumeResultCannotPublishTheSwitch()
    {
        using var ledger = new MessageLedger(Database);
        using var transport = new Capture();
        using var http = new HttpClient(transport);
        var adapter = await Bot(http);
        var input = Input("1", "/resume first");
        ledger.Bind(input.ScopeId, "a", title: "First");
        ledger.Bind(input.ScopeId, "b", title: "Second");
        var pump = new MessagePump(ledger, adapter, Start, (_, _, _) => throw new InvalidOperationException(),
            control: (_, message, _, _) =>
            {
                if (message.EventId == "2") adapter.Settings.Users.Remove("12");
                return Task.FromResult(new MessagingControlResult("switched", message.EventId == "1" ? "unrelated" : "a"));
            });
        pump.Offer(input);
        await pump.DrainAsync(Token);
        Assert.Contains("unchanged", (await transport.Next()).Text);
        Assert.Equal("b", ledger.GetRoute(input.ScopeId));
        pump.Offer(input with { EventId = "2" });
        await pump.DrainAsync(Token);
        Assert.Equal("b", ledger.GetRoute(input.ScopeId));
        Assert.False(transport.HasMore);
    }

    [Fact]
    public void AmbiguousNamesAndUncommittedBranchesNeverSilentlySwitchTheConversation()
    {
        using var ledger = new MessageLedger(Database);
        var source = Input("10", "/branch Unfinished");
        ledger.Bind(source.ScopeId, "a", title: "Duplicate");
        ledger.Bind(source.ScopeId, "b", title: "DUPLICATE");
        ledger.Enqueue(source);
        var work = ledger.Take("telegram", "500")!;
        ledger.Enqueue(Input("11", "/stop"));
        ledger.Ready(work.Id, "stale", "orphan", title: "Unfinished");
        Assert.Null(ledger.Resume(source.ScopeId, "b", "duplicate").Target);
        Assert.Null(ledger.Resume(source.ScopeId, "b", "orphan").Target);
        Assert.DoesNotContain("Unfinished", ledger.Resume(source.ScopeId, "b", "full").Reply);
        Assert.Equal("a", ledger.Resume(source.ScopeId, "b", "1").Target);
        Assert.Equal("b", ledger.GetRoute(source.ScopeId));
    }

    [Fact]
    public void ExistingJournalsAdoptOnlyTheirCurrentBindingAndReopeningDoesNotLoseNames()
    {
        var source = Input("1", "question");
        using (var ledger = new MessageLedger(Database))
            ledger.Bind(source.ScopeId, "original");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            db.Open();
            using var drop = db.CreateCommand();
            drop.CommandText = "DROP TABLE route_history";
            drop.ExecuteNonQuery();
        }
        using (var upgraded = new MessageLedger(Database))
            upgraded.Bind(source.ScopeId, "next", title: "New name");
        using var reopened = new MessageLedger(Database);
        Assert.Equal("original", reopened.Resume(source.ScopeId, "next", "full 1").Target);
        Assert.Contains("New name", reopened.Title(source.ScopeId, "next"));
    }
}
