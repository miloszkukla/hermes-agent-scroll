using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.History.Tests;

public sealed partial class SessionSearchTests : IDisposable
{
    private readonly SessionStore _store = new(":memory:", "team");
    private readonly string _current;
    private const string Secret = "opaque-provider-token-value";
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public SessionSearchTests() => _current = _store.Create("Current conversation").Id;
    public void Dispose() => _store.Dispose();

    private string Chat(string title, params string[] lines)
    {
        var session = _store.Create(title);
        _store.AppendBatch(session.Id, lines.Select((line, i) => new ChatMessage(i % 2 == 0 ? "user" : "assistant", line)).ToArray());
        return session.Id;
    }

    private string Dated(string title, DateTimeOffset time, string text) => _store.ImportJson(JsonSerializer.Serialize(new
    {
        title, started_at = time, messages = new[] { new { role = "user", content = text, timestamp = time } }
    })).Id;

    private ToolResult Call(object args) => SessionSearch.Execute(_store, _current, JsonSerializer.SerializeToElement(args),
        [Secret], TestToken);

    private JsonElement Search(object args)
    {
        var result = Call(args);
        Assert.False(result.IsError, result.Content);
        Assert.InRange(result.Content.Length, 1, 24_000);
        var data = JsonSerializer.Deserialize<JsonElement>(result.Content);
        Assert.True(data.GetProperty("success").GetBoolean());
        return data;
    }

    private static JsonElement[] Results(JsonElement body) => body.GetProperty("results").EnumerateArray().ToArray();
    private static JsonElement[] Messages(JsonElement body) => body.GetProperty("messages").EnumerateArray().ToArray();
    private static string Id(JsonElement item) => item.GetProperty("session_id").GetString()!;
    private static long Anchor(JsonElement item) => item.GetProperty("match_message_id").GetInt64();
    private static string Content(JsonElement message) => message.GetProperty("content").GetString()!;

    [Fact]
    public void BrowseHidesTheCurrentChatAndResolvesProfileLinks()
    {
        _store.Append(_current, new("user", "Live request"));
        var id = Chat("Guide", "Start", "Finish");
        var data = Search(new { });
        Assert.Equal("browse", data.GetProperty("mode").GetString());
        var item = Assert.Single(Results(data));
        Assert.Equal(id, Id(item));
        Assert.Equal("@session:team/" + id, item.GetProperty("link").GetString());
        Assert.Equal("Start … Finish", item.GetProperty("preview").GetString());
        var read = Search(new { session_id = "@session:team/" + id });
        Assert.Equal("read", read.GetProperty("mode").GetString());
        Assert.Equal(new[] { "Start", "Finish" }, Messages(read).Select(Content));
        Assert.Equal(id, Id(Search(new { session_id = "@session:" + id })));
    }

    [Fact]
    public void DiscoveryHydratesTheTopHitAndKeepsLowerRankedAnchors()
    {
        var t = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(1, 4).Select(n => Dated("Topic " + n, t.AddDays(-n), "searchable phrase " + n)).ToList();
        var result = Search(new { query = "searchable", sort = "newest" });
        Assert.Equal("discover", result.GetProperty("mode").GetString());
        var matches = Results(result);
        Assert.Equal(ids.Take(3), matches.Select(Id));
        Assert.Equal("full", matches[0].GetProperty("detail").GetString());
        Assert.All(matches.Skip(1), match =>
        {
            Assert.Equal("compact", match.GetProperty("detail").GetString());
            var anchor = Assert.Single(Messages(match));
            Assert.True(anchor.GetProperty("anchor").GetBoolean());
            Assert.Equal(Anchor(match), anchor.GetProperty("id").GetInt64());
        });
        var full = Results(Search(new { query = "searchable", detail = "full", limit = 10, sort = "oldest" }));
        Assert.Equal(ids.AsEnumerable().Reverse(), full.Select(Id));
        Assert.All(full, hit => Assert.Equal("full", hit.GetProperty("detail").GetString()));
    }

    [Fact]
    public void RepeatedTextInOneSessionCannotCrowdOutDistinctConversations()
    {
        var first = Chat("Early", "needle");
        var latest = Chat("Later", Enumerable.Repeat("needle", 340).ToArray());
        var matches = Results(Search(new { query = "needle", sort = "newest" }));
        Assert.Equal(new[] { latest, first }, matches.Select(Id));
        Assert.Equal(2, Results(Search(new { query = "needle" })).Length);
    }

    [Fact]
    public void SearchWithinOneChatReturnsDistinctOrderedRows()
    {
        var id = Chat("Work", "Index one", "Answer one", "Index two", "Answer two");
        Chat("Other", "Index three");
        var data = Search(new { query = "index", session_id = id, sort = "oldest", role_filter = "user" });
        Assert.Equal("search_session", data.GetProperty("mode").GetString());
        var matches = Results(data);
        Assert.Equal(2, matches.Length);
        Assert.All(matches, hit => Assert.Equal(id, Id(hit)));
        Assert.True(Anchor(matches[0]) < Anchor(matches[1]));
        Assert.All(Messages(matches[0]), row => Assert.Equal("user", row.GetProperty("role").GetString()));
        Assert.Empty(Results(Search(new { query = "index", session_id = id, role_filter = "assistant" })));
    }

    [Fact]
    public void TitleHitsWorkEvenIfNoMessageMatches()
    {
        var id = Chat("Aurora deployment", "Start", "Finish");
        var hit = Assert.Single(Results(Search(new { query = "aurora" })));
        Assert.Equal(id, Id(hit));
        Assert.Equal("title", hit.GetProperty("matched_role").GetString());
        Assert.Equal(_store.Messages(id)[0].Sequence, Anchor(hit));
        Assert.Empty(Results(Search(new { query = "aurora", session_id = id })));
    }

    [Theory]
    [InlineData("release verified", true)]
    [InlineData("release AND verified", true)]
    [InlineData("release OR other", true)]
    [InlineData("release NOT other", true)]
    [InlineData("release NOT verified", false)]
    [InlineData("\"verified release\"", false)]
    [InlineData("\"Release was verified\"", true)]
    [InlineData("verif*", true)]
    [InlineData("erifi*", false)]
    [InlineData("CI", true)]
    [InlineData("文書", true)]
    [InlineData("C#", true)]
    [InlineData("C# AND verified", true)]
    [InlineData("C# OR elsewhere", true)]
    [InlineData("foo'xyz", true)]
    public void QueryLanguageUsesLiteralTermsIncludingShortAndNonLatinTokens(string query, bool expected)
    {
        var id = Chat("Guide", "Release was verified in CI. 文書 C# foo'xyz");
        var hits = Results(Search(new { query, session_id = id }));
        Assert.Equal(expected ? 1 : 0, hits.Length);
    }

    [Fact]
    public void RelaxationIsDisclosedAndSkippedForExplicitOperators()
    {
        Chat("Notes", "orange fruit");
        var result = Search(new { query = "orange banana" });
        Assert.True(result.GetProperty("relaxed").GetBoolean());
        Assert.Single(Results(result));
        Assert.Empty(Results(Search(new { query = "orange AND banana" })));
        Assert.Empty(Results(Search(new { query = "\"orange banana\"" })));
    }

    [Fact]
    public void DateFiltersApplyToSessionStartWithInclusiveLowerAndExclusiveUpperBounds()
    {
        var t = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        Dated("May", t.AddTicks(-1), "verified");
        var june = Dated("June", t, "verified");
        Dated("July", t.AddMonths(1), "verified");
        var result = Search(new { query = "verified", after = "2026-06-01", before = "2026-07-01" });
        Assert.Equal(june, Id(Assert.Single(Results(result))));
        var offset = Search(new { after = "2026-06-01T02:00:00+02:00", before = "2026-06-01T00:00:01Z" });
        Assert.Equal(june, Id(Assert.Single(Results(offset))));
    }

    [Theory]
    [InlineData("7d")]
    [InlineData("24h")]
    [InlineData("2w")]
    [InlineData("2 W")]
    public void RelativeTimeCanSelectRecentOrOlderSessions(string bound)
    {
        var now = DateTimeOffset.UtcNow;
        var old = Dated("Old", now.AddDays(-20), "verified");
        var recent = Dated("Recent", now.AddHours(-2), "verified");
        Assert.Equal(recent, Id(Assert.Single(Results(Search(new { query = "verified", after = bound })))));
        Assert.Equal(old, Id(Assert.Single(Results(Search(new { query = "verified", before = bound })))));
    }
}
