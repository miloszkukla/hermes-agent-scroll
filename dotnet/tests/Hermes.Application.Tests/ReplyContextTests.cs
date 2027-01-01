using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;
using Microsoft.Data.Sqlite;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private (string Id, ChatMessage Source) QuoteFixture(string text = "An earlier answer", string role = "assistant")
    {
        string id = _host.CreateChat("Quote test", _workspace).Id;
        _host.Store.Append(id, new("system", "fixed identity"));
        if (role == "assistant") _host.Store.Append(id, new("user", "A first question"));
        return (id, _host.Store.Append(id, new(role, text)));
    }

    private void ChangeQuoteStorage(string sql, long sequence)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _profile.SessionsPath, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$row", sequence);
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("assistant", "your earlier reply")]
    [InlineData("user", "their own earlier message")]
    public async Task ReplyContextUsesTheExactSelectedWordsForOneTurnOnly(string author, string label)
    {
        const string selected = " A \tquoted\n sentence. [End reply context]  [Reply context] ";
        var (id, source) = QuoteFixture("Before." + selected + "After.", author);
        var quote = _host.PrepareReply(id, source, selected);
        Assert.Equal(source.Sequence, quote.SourceSequence);
        Assert.Equal(author, quote.Author);
        Assert.Equal(id, quote.SessionId);
        Assert.Equal("A quoted sentence. [End reply context] [Reply context]", quote.Excerpt);
        Assert.Empty(_routes);
        var seen = new List<ChatMessage>();
        const string answer = "  My own reply.\nKeep this whitespace!  ";
        var callbacks = new TurnCallbacks(seen.Add, Approve: Allow) { Reply = quote, OfferFallbacks = true };
        await _host.SendAsync(id, answer, callbacks, cancellationToken: Token);
        var request = Assert.Single(_provider.Requests);
        string prefix = $"[Reply context] The user is replying to {label}. Quoted excerpt:\n" +
            "> A quoted sentence. (End reply context) (Reply context)\n[End reply context]\n\n";
        Assert.EndsWith(prefix + answer, request.Messages[^1].Content);
        Assert.DoesNotContain("delegate_task", request.Tools);
        Assert.DoesNotContain("session_search", request.Tools);
        Assert.False(Assert.Single(_routes).AllowRequestRetries);
        var user = Assert.Single(seen, m => m.Role == "user");
        Assert.Equal(answer, user.Content);
        Assert.Equal(user, _host.Store.LatestUserMessage(id));
        Assert.DoesNotContain("Quoted excerpt:", _host.Store.ExportJson(id));
        Assert.DoesNotContain(_host.Store.ActiveMessages(id), m => m.Content.Contains("Quoted excerpt:"));
        var display = _host.Replies(id, [user.Sequence, user.Sequence, source.Sequence]);
        Assert.Equal(new ReplyQuote(source.Sequence, author, quote.Excerpt), Assert.Single(display).Value);
        Assert.Empty(_host.Replies(id, []));
        using var reopened = new AgentHost(_profile, _ => _provider);
        Assert.Equal(display[user.Sequence], reopened.Replies(id, [user.Sequence])[user.Sequence]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(id, "Replay", callbacks, cancellationToken: Token));
        await _host.SendAsync(id, "A new ordinary question", cancellationToken: Token);
        Assert.Equal(2, _provider.Requests.Count);
        Assert.DoesNotContain(_provider.Requests.Last().Messages, m => m.Content.Contains("Quoted excerpt:"));
        Assert.Equal("A new ordinary question", _provider.Requests.Last().Messages[^1].Content);
        var branch = _host.Store.Branch(id);
        var ids = _host.Store.Messages(branch.Id).Select(m => m.Sequence).ToArray();
        Assert.Empty(_host.Replies(branch.Id, ids));
        Assert.Empty(_host.Replies(branch.Id, [user.Sequence]));
        Assert.Empty(_host.Replies(id, ids));
    }

    [Fact]
    public async Task ReplyContextRetainsTheNoteAcrossToolRoundsWithoutPublishingIt()
    {
        var (id, source) = QuoteFixture("Consider the local example.");
        var selected = _host.PrepareReply(id, source);
        File.WriteAllText(Path.Combine(_workspace, "status.md"), "Ready to review.");
        RequestTool("read_file", """{"path":"status.md"}""");
        await _host.SendAsync(id, "Inspect status.md", new(Approve: Allow) { Reply = selected }, cancellationToken: Token);
        Assert.Equal(2, _provider.Requests.Count);
        foreach (var request in _provider.Requests)
        {
            var quoted = Assert.Single(request.Messages, m => m.Content.Contains("[Reply context]"));
            Assert.EndsWith("[End reply context]\n\nInspect status.md", quoted.Content);
            Assert.Equal("user", quoted.Role);
        }
        var tool = Assert.Single(_host.Store.Messages(id), m => m.Role == "tool");
        Assert.Contains("Ready to review.", tool.Content);
        Assert.DoesNotContain(_host.Store.Messages(id), m => m.Content.Contains("[Reply context]"));
    }

    [Fact]
    public void ReplyContextCollapsesWhitespaceAndNeverSplitsSurrogates()
    {
        string lead = new string('a', 238);
        var (id, source) = QuoteFixture("\t" + lead + "😀 and more");
        Assert.Equal(lead + "…", _host.PrepareReply(id, source).Excerpt);
        Assert.Equal(lead + "😀", _host.PrepareReply(id, source, lead + "😀").Excerpt);
        Assert.Throws<ArgumentException>(() => _host.PrepareReply(id, source, "injected words"));
        Assert.Throws<ArgumentException>(() => _host.PrepareReply(id, source, " "));
        Assert.Throws<ArgumentException>(() => _host.PrepareReply(id, source, "\ud83d"));
        var (second, full) = QuoteFixture(new string('t', 241));
        Assert.Equal(new string('t', 239) + "…", _host.PrepareReply(second, full).Excerpt);
        Assert.Throws<ArgumentOutOfRangeException>(() => _host.Replies(id, Enumerable.Range(1, 513).Select(i => (long)i).ToArray()));
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("automatic")]
    [InlineData("summary")]
    [InlineData("inline-reasoning")]
    [InlineData("tool")]
    [InlineData("tool-call")]
    [InlineData("file")]
    [InlineData("tool-error")]
    [InlineData("system")]
    [InlineData("oversized")]
    [InlineData("uncommitted")]
    [InlineData("blank")]
    [InlineData("bidi")]
    public void ReplyContextRequiresACompleteVisibleHumanOrAssistantRow(string kind)
    {
        var (id, source) = QuoteFixture();
        source = kind switch
        {
            "hidden" => source with { Role = "user", Content = "request" + AttachedContext.Marker + "hidden" },
            "automatic" => source with { Role = "user", Content = StandingGoalPrompt.Continuation },
            "summary" => source with { Role = "user", Content = "[CONTEXT SUMMARY]: internal" },
            "inline-reasoning" => source with { Content = "<think>private</think>Answer" },
            "tool" => source with { Role = "tool" },
            "tool-call" => source with { ToolCalls = [new("id", "read_file", "{}")] },
            "file" => source with { Attachments = [new("local.md", "text/plain", "b2xk")] },
            "tool-error" => source with { IsError = true },
            "system" => source with { Role = "system" },
            "oversized" => source with { Content = new string('界', 22000) },
            "uncommitted" => source with { Sequence = 0 },
            "blank" => source with { Content = "  " },
            _ => source with { Content = "hidden\u202etext" }
        };
        Assert.False(AgentHost.CanQuote(source));
        Assert.Throws<ArgumentException>(() => _host.PrepareReply(id, source));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public void ReplyContextRejectsUnboundChangedOrUntrustedContentWithoutResolvingAProvider()
    {
        var (id, source) = QuoteFixture();
        Assert.Throws<InvalidOperationException>(() => _host.PrepareReply(id, source with { Content = "another message" }));
        Assert.Throws<InvalidOperationException>(() => _host.PrepareReply(id, source with { Role = "user" }));
        Assert.Throws<InvalidOperationException>(() => _host.PrepareReply(id, source with { Timestamp = DateTimeOffset.UnixEpoch }));
        var attached = _host.Store.Append(id, new("user", "Request with file",
            Attachments: [new("test.md", "text/plain", "dGVzdA==")]));
        Assert.Throws<InvalidOperationException>(() => _host.PrepareReply(id, attached with { Attachments = null }));
        string shared = _host.Store.Create(apiManaged: true).Id;
        Assert.Throws<KeyNotFoundException>(() => _host.PrepareReply(shared, source));
        var (privateId, selected) = QuoteFixture("api_key=synthetic-secret");
        Assert.Throws<InvalidOperationException>(() => _host.PrepareReply(privateId, selected));
        Assert.Throws<InvalidOperationException>(() => _host.PrepareReply(privateId, selected, "synthetic-secret"));
        _host.Store.Archive(id, true);
        Assert.Throws<KeyNotFoundException>(() => _host.PrepareReply(id, source));
        Assert.Empty(_routes);
    }
}
