using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.History.Tests;

public sealed partial class SessionSearchTests
{
    [Fact]
    public void ReadShowsBothEndsAndScrollWalksTheMiddleByRealMessageIds()
    {
        var id = Chat("Long", Enumerable.Range(1, 50).Select(n => $"Line {n}").ToArray());
        var transcript = Search(new { session_id = id });
        Assert.True(transcript.GetProperty("truncated").GetBoolean());
        Assert.Equal(50, transcript.GetProperty("message_count").GetInt32());
        var rows = Messages(transcript);
        Assert.Equal(30, rows.Length);
        Assert.Equal("Line 20", Content(rows[19]));
        Assert.Equal("Line 41", Content(rows[20]));
        Assert.Equal("Line 1 … Line 50", transcript.GetProperty("summary").GetString());
        var anchor = rows[19].GetProperty("id").GetInt64();
        var result = Search(new { session_id = id, around_message_id = anchor, window = 2, query = "different" });
        Assert.Equal("scroll", result.GetProperty("mode").GetString());
        var window = Messages(result);
        Assert.Equal(new[] { "Line 18", "Line 19", "Line 20", "Line 21", "Line 22" }, window.Select(Content));
        Assert.True(window[2].GetProperty("anchor").GetBoolean());
        Assert.Equal(17, result.GetProperty("messages_before").GetInt32());
        Assert.Equal(28, result.GetProperty("messages_after").GetInt32());
        var next = Search(new { session_id = id, around_message_id = window[^1].GetProperty("id").GetInt64(), window = 2 });
        Assert.Equal("Line 24", Content(Messages(next)[^1]));
    }

    [Fact]
    public void FullDiscoveryIncludesDisjointBookendsAndAnAnchor()
    {
        var id = Chat("Long", Enumerable.Range(1, 32).Select(n => n == 16 ? "anchorword" : $"Line {n}").ToArray());
        var hit = Assert.Single(Results(Search(new { query = "anchorword" })));
        Assert.Equal(id, Id(hit));
        Assert.Equal(11, Messages(hit).Length);
        Assert.Equal("anchorword", Content(Messages(hit)[5]));
        Assert.Equal(3, hit.GetProperty("bookend_start").GetArrayLength());
        Assert.Equal("Line 1", Content(hit.GetProperty("bookend_start")[0]));
        Assert.Equal("Line 32", Content(hit.GetProperty("bookend_end")[2]));
        Assert.Equal("Line 1 … Line 32", hit.GetProperty("summary").GetString());
        Assert.Equal(10, hit.GetProperty("messages_before").GetInt32());
        Assert.Equal(11, hit.GetProperty("messages_after").GetInt32());
    }

    [Fact]
    public void CurrentLiveRowsAreHiddenButCompactedOriginalsRemainRecoverable()
    {
        var old = _store.Append(_current, new("user", "archivedword"));
        var end = _store.Append(_current, new("assistant", "archived reply"));
        var active = _store.Append(_current, new("user", "activeword"));
        Assert.Empty(Results(Search(new { query = "archivedword" })));
        _store.Compact(_current, end.Sequence, new("user", "hiddenword"));
        Assert.Empty(Results(Search(new { query = "hiddenword" })));
        Assert.Empty(Results(Search(new { query = "activeword" })));
        var hit = Assert.Single(Results(Search(new { query = "archivedword" })));
        Assert.Equal(_current, Id(hit));
        Assert.Equal(old.Sequence, Anchor(hit));
        var window = Search(new { session_id = _current, around_message_id = old.Sequence });
        Assert.All(Messages(window), row => Assert.True(row.GetProperty("compacted").GetBoolean()));
        Assert.Equal(2, Messages(window).Length);
        Assert.DoesNotContain("activeword", window.GetRawText());
        Assert.True(Call(new { session_id = _current, around_message_id = active.Sequence }).IsError);
    }

    [Fact]
    public void SearchGroupsSharedBranchesAndExcludesTheEntireFamily()
    {
        var root = Chat("Plan", "sharedword", "finished");
        var child = _store.Branch(root).Id;
        var leaf = _store.Branch(child).Id;
        var other = Chat("Other", "sharedword");
        var results = Results(Search(new { query = "sharedword", limit = 10 }));
        Assert.Equal(2, results.Length);
        var family = Assert.Single(results, hit => Id(hit) != other);
        Assert.Equal(root, family.GetProperty("lineage_root").GetString());
        var anchor = Anchor(family);
        Assert.Contains(_store.Messages(Id(family)), row => row.Sequence == anchor);
        Assert.Equal(other, Id(Assert.Single(Results(Search(new { query = "sharedword", exclude_session_ids = new[] { leaf } })))));
        Assert.Equal(other, Id(Assert.Single(Results(Search(new { exclude_session_ids = new[] { child } })))));
        var meta = Search(new { session_id = leaf }).GetProperty("session_meta");
        Assert.Equal(root, meta.GetProperty("lineage_root").GetString());
        Assert.Equal(child, meta.GetProperty("parent_session_id").GetString());
    }

    [Fact]
    public void AncestorSearchRequiresOptInAndNeverReadsSiblingOrChildOnlyContent()
    {
        var root = Chat("Base", "shared", "done");
        var branch = _store.Branch(root).Id;
        var sibling = _store.Branch(root).Id;
        _store.Append(root, new("user", "needle in parent"));
        _store.Append(sibling, new("user", "needle in sibling"));
        var anchor = _store.Append(branch, new("user", "needle in branch"));
        var other = _store.Branch(branch).Id;
        _store.Append(other, new("user", "needle in child"));
        var local = Results(Search(new { session_id = branch, query = "needle" }));
        Assert.Equal(branch, Id(Assert.Single(local)));
        var family = Results(Search(new { session_id = branch, query = "needle", include_lineage = true }));
        Assert.Equal(new[] { root, branch }.Order(), family.Select(Id).Order());
        Assert.True(Call(new { session_id = sibling, around_message_id = anchor.Sequence }).IsError);
    }

    [Fact]
    public void DenseWindowsAlwaysFitTheBudgetAndPreserveTheAnchorAndUnicode()
    {
        var text = string.Concat(Enumerable.Repeat("💡\n\"文書\"", 1_000));
        var id = Chat("Large", Enumerable.Repeat(text, 41).ToArray());
        var anchor = _store.Messages(id)[20].Sequence;
        var data = Search(new { session_id = id, around_message_id = anchor, window = 40 });
        var rows = Messages(data);
        Assert.Equal(41, rows.Length);
        Assert.Equal(anchor, rows[20].GetProperty("id").GetInt64());
        Assert.True(rows[20].GetProperty("anchor").GetBoolean());
        Assert.All(rows, item =>
        {
            Assert.True(item.GetProperty("content_truncated").GetBoolean());
            Assert.DoesNotContain("�", Content(item));
        });
        Assert.Equal(30, Messages(Search(new { session_id = id })).Length);
    }

    [Fact]
    public void LargeDiscoveryPreservesEveryMatchNearTheEndOfLongMessages()
    {
        for (var i = 0; i < 10; i++)
            Chat("Long " + i, new string('a', 14_000) + " finalneedle " + i, new string('z', 10_000));
        var results = Results(Search(new { query = "finalneedle", limit = 25, detail = "full" }));
        Assert.Equal(10, results.Length);
        Assert.All(results, hit =>
        {
            Assert.Contains("finalneedle", hit.GetProperty("snippet").GetString());
            var anchor = Assert.Single(Messages(hit), row => row.TryGetProperty("anchor", out _));
            Assert.Contains("finalneedle", Content(anchor));
        });
    }
}
