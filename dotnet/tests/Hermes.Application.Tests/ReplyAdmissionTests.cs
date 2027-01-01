using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Microsoft.Data.Sqlite;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("owner")]
    [InlineData("session")]
    [InlineData("source")]
    [InlineData("source-restored")]
    [InlineData("hidden")]
    [InlineData("newer")]
    [InlineData("queue")]
    [InlineData("credentials")]
    [InlineData("provider")]
    [InlineData("tools")]
    [InlineData("command")]
    [InlineData("attachment")]
    [InlineData("reference")]
    [InlineData("expanded")]
    [InlineData("unattended")]
    [InlineData("workspace-only")]
    [InlineData("model")]
    [InlineData("steering")]
    [InlineData("live")]
    [InlineData("recall")]
    public async Task ReplyContextRevalidatesTheExactSelectionUnderTheSendClaim(string change)
    {
        var (id, source) = QuoteFixture();
        var quote = _host.PrepareReply(id, source);
        using var peer = new AgentHost(_profile, _ => _provider);
        var host = change == "owner" ? peer : _host;
        if (change == "session") id = _host.CreateChat().Id;
        if (change == "newer") host.Store.Append(id, new("assistant", "newer"));
        if (change == "queue") host.Store.EnqueueInput(id, "held", []);
        if (change == "credentials") host.ConfigureTemporary(host.Settings, "a-different-synthetic-key");
        if (change == "provider") host.ConfigureTemporary(host.Settings with { BaseUrl = "https://different.invalid/v1" });
        if (change == "tools") host.ConfigureTemporary(host.Settings with { Access = AccessMode.Chat });
        if (change is "source" or "source-restored")
            ChangeQuoteStorage("UPDATE messages SET content='edited' WHERE id=$row", source.Sequence);
        if (change == "source-restored")
            ChangeQuoteStorage("UPDATE messages SET content='An earlier answer' WHERE id=$row", source.Sequence);
        if (change == "hidden")
            ChangeQuoteStorage("UPDATE messages SET visible=0 WHERE id=$row", source.Sequence);
        using var live = change == "live" ? host.ArmLiveReply(id) : null;
        using var steering = change == "steering" ? new TurnSteering() : null;
        var callbacks = new TurnCallbacks(Approve: Allow, Steering: steering)
        {
            Reply = quote, LiveReply = live,
            RecalledInput = change == "recall" ? host.RecallInput(id, 0, false, "") : null
        };
        var text = change switch
        {
            "command" => " /new example",
            "reference" => "read @file:x.md",
            "expanded" => "process" + AttachedContext.Marker + "hidden",
            _ => "no implicit reply"
        };
        ChatAttachment[]? files = change == "attachment" ? [new("file.md", "text/plain", "b2xk")] : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SendAsync(id, text, callbacks, files, Token,
            unattended: change == "unattended", workspaceOnly: change == "workspace-only",
            modelOverride: change == "model" ? "another" : null));
        Assert.Empty(_provider.Requests);
        Assert.DoesNotContain(host.Store.Messages(id), m => m.Content == text);
        if (live != null) Assert.False(live.Closed);
        if (change == "queue") Assert.Equal("held", Assert.Single(host.Store.QueuedInputs(id)).Text);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("queue")]
    [InlineData("source")]
    public async Task ReplyContextRejectsChangesDuringProviderPreparation(string change)
    {
        var (id, source) = QuoteFixture();
        using var host = new AgentHost(_profile, _ =>
        {
            if (change == "provider") _host.Configure(_host.Settings with { BaseUrl = "https://changed.invalid/v1" });
            if (change == "queue") _host.Store.EnqueueInput(id, "pending", []);
            if (change == "source") ChangeQuoteStorage("UPDATE messages SET content='altered' WHERE id=$row", source.Sequence);
            return _provider;
        });
        var quote = host.PrepareReply(id, source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SendAsync(id, "quote", new() { Reply = quote },
            cancellationToken: Token));
        Assert.Empty(_provider.Requests);
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content == "quote");
    }

    [Fact]
    public async Task ReplyContextUserAndMetadataAreInsertedInTheSameTransaction()
    {
        var (id, source) = QuoteFixture();
        var before = _host.Store.Messages(id);
        var quote = _host.PrepareReply(id, source);
        ChangeQuoteStorage("""
            CREATE TRIGGER reject_test_quote BEFORE INSERT ON reply_quotes
            BEGIN SELECT RAISE(ABORT,'synthetic quote failure'); END
            """, source.Sequence);
        await Assert.ThrowsAsync<SqliteException>(() => _host.SendAsync(id, "not committed", new() { Reply = quote },
            cancellationToken: Token));
        Assert.Equal(before, _host.Store.Messages(id));
        Assert.Empty(_provider.Requests);
        ChangeQuoteStorage("DROP TRIGGER reject_test_quote", source.Sequence);
        await _host.SendAsync(id, "committed", new() { Reply = quote }, cancellationToken: Token);
        long reply = _host.Store.LatestUserMessage(id)!.Sequence;
        Assert.Single(_host.Replies(id, [reply]));
        ChangeQuoteStorage("UPDATE reply_quotes SET excerpt='forged' WHERE message_id=$row", reply);
        Assert.Empty(_host.Replies(id, [reply]));
        ChangeQuoteStorage("UPDATE reply_quotes SET excerpt='An earlier answer' WHERE message_id=$row", reply);
        Assert.Single(_host.Replies(id, [reply]));
        ChangeQuoteStorage("UPDATE messages SET content='no longer the same' WHERE id=$row", source.Sequence);
        Assert.Empty(_host.Replies(id, [reply]));
    }

    [Fact]
    public async Task ReplyContextCannotMoveToACopyOfTheSameDatabase()
    {
        var (id, source) = QuoteFixture();
        var quote = _host.PrepareReply(id, source);
        await _host.SendAsync(id, "This reply", new() { Reply = quote }, cancellationToken: Token);
        long sequence = _host.Store.LatestUserMessage(id)!.Sequence;
        var next = _host.PrepareReply(id, source);
        _host.Dispose();
        File.Move(_profile.SessionsPath, _profile.SessionsPath + ".original");
        File.Copy(_profile.SessionsPath + ".original", _profile.SessionsPath);
        using var replacement = new AgentHost(_profile, _ => _provider);
        Assert.Equal("This reply", replacement.Store.LatestUserMessage(id)!.Content);
        Assert.Empty(replacement.Replies(id, [sequence]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.SendAsync(id, "Unreviewed copy",
            new() { Reply = next }, cancellationToken: Token));
        Assert.Single(_provider.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplyContextReachesOnlyOnePhysicalRequestWithoutRetryOrFallback(bool reject)
    {
        using var handler = new ModelOptionsHandler { Reject = reject };
        using var http = new HttpClient(handler);
        using var host = new AgentHost(new Profile(_root.FullName, "quote-wire"), p => new HttpChatProvider(http, p));
        host.Configure(FastOptions with { BaseUrl = "https://quote.invalid/v1" });
        var chat = host.CreateInteractiveChat();
        var source = host.Store.Append(chat.Id, new("assistant", "Pin this earlier answer."));
        var selection = host.PrepareReply(chat.Id, source, "earlier answer");
        int approvals = 0;
        var callbacks = new TurnCallbacks(Approve: (_, _) => { approvals++; return Task.FromResult(true); })
            { Reply = selection, OfferFallbacks = true };
        var run = host.SendAsync(chat.Id, "One reply", callbacks, cancellationToken: Token);
        if (reject) await Assert.ThrowsAsync<HttpRequestException>(() => run);
        else Assert.Equal("Visible answer.", (await run).Content);
        Assert.Equal(0, approvals);
        var request = Assert.Single(handler.Requests);
        string? text = request.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString();
        Assert.Equal("[Reply context] The user is replying to your earlier reply. Quoted excerpt:\n" +
            "> earlier answer\n[End reply context]\n\nOne reply", text);
        Assert.Equal("One reply", host.Store.LatestUserMessage(chat.Id)!.Content);
    }

    [Fact]
    public async Task ReplyContextIsSuppressedWhenSourceChangesAfterAdmission()
    {
        var (id, source) = QuoteFixture();
        var quote = _host.PrepareReply(id, source);
        var callbacks = new TurnCallbacks(Committed: m =>
        {
            if (m.Role == "user") ChangeQuoteStorage("UPDATE messages SET content='changed' WHERE id=$row", source.Sequence);
        }) { Reply = quote };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(id, "typed", callbacks, cancellationToken: Token));
        Assert.Empty(_provider.Requests);
        var saved = _host.Store.LatestUserMessage(id)!;
        Assert.Equal("typed", saved.Content);
        Assert.Empty(_host.Replies(id, [saved.Sequence]));
    }

    [Fact]
    public async Task ReplyContextDoesNotProjectOntoAnInterveningTurn()
    {
        var (id, source) = QuoteFixture();
        var quote = _host.PrepareReply(id, source);
        var callbacks = new TurnCallbacks(Committed: m =>
        {
            if (m.Role == "user") _host.Store.Append(id, new("user", "Intervening text"));
        }) { Reply = quote };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(id, "My own text", callbacks, cancellationToken: Token));
        Assert.Empty(_provider.Requests);
        var rows = _host.Store.Messages(id);
        var headers = _host.Replies(id, rows.Select(row => row.Sequence).ToArray());
        Assert.Equal(rows[^2].Sequence, Assert.Single(headers).Key);
        Assert.Equal("Intervening text", rows[^1].Content);
    }

    [Fact]
    public async Task ReplyContextChargesTheEphemeralNoteAgainstTheActualInputWindow()
    {
        const string text = "An exact selection.";
        _host.Configure(_host.Settings with { Access = AccessMode.Chat });
        var (first, _) = QuoteFixture(new string('界', 240));
        await _host.SendAsync(first, text, cancellationToken: Token);
        var baseline = Assert.Single(_provider.Requests);
        Assert.Empty(baseline.Tools);
        int room = ContextCompressor.EstimateTokens(baseline.Messages) + 10;
        _host.Configure(_host.Settings with { ContextWindow = 4096, OutputTokens = 4096 - room });
        var (plain, _) = QuoteFixture(new string('界', 240));
        await _host.SendAsync(plain, text, cancellationToken: Token);
        var (id, source) = QuoteFixture(new string('界', 240));
        var quote = _host.PrepareReply(id, source);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(id, text,
            new() { Reply = quote }, cancellationToken: Token));
        Assert.Contains("input tokens", error.Message);
        Assert.Equal(2, _provider.Requests.Count);
        Assert.DoesNotContain("[Reply context]", _host.Store.ExportJson(id));
    }

    [Fact]
    public async Task ReplyContextNeverEntersAutomaticOrManualSummaries()
    {
        _host.Configure(_host.Settings with { Access = AccessMode.Chat, ContextWindow = 8192, OutputTokens = 1024 });
        var (id, source) = QuoteFixture("The earlier planning note.");
        var filler = Enumerable.Range(1, 15).SelectMany(i => new ChatMessage[]
        {
            new("user", $"Task {i} " + new string('a', 2500)),
            new("assistant", $"Answer {i} " + new string('b', 2500))
        }).ToArray();
        _host.Store.AppendBatch(id, filler);
        var quote = _host.PrepareReply(id, source);
        await _host.SendAsync(id, "Explain that note.", new() { Reply = quote }, cancellationToken: Token);
        Assert.True(_provider.Requests.Count >= 2);
        Assert.Contains("[Reply context]", _provider.Requests.Last().Messages[^1].Content);
        foreach (var request in _provider.Requests.SkipLast(1))
            Assert.DoesNotContain(request.Messages, m => m.Content.Contains("[Reply context]"));
        Assert.DoesNotContain(_host.Store.ActiveMessages(id), m => m.Content.Contains("[Reply context]"));
        long reply = _host.Store.LatestUserMessage(id)!.Sequence;
        _provider.Requests.Clear();
        _host.Store.AppendBatch(id, filler);
        var applied = await _host.CompressAsync(id, token: Token, keepLast: 1);
        Assert.True(applied.Changed);
        Assert.NotEmpty(_provider.Requests);
        foreach (var request in _provider.Requests)
            Assert.DoesNotContain(request.Messages, m => m.Content.Contains("[Reply context]"));
        Assert.DoesNotContain(_host.Store.ActiveMessages(id), m => m.Content.Contains("[Reply context]"));
        Assert.Single(_host.Replies(id, [reply]));
    }
}
