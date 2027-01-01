using System.Text.Json;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.History.Tests;

public sealed partial class SessionSearchTests
{
    [Fact]
    public void SeparateProfilesInOneDatabaseNeverShareLinksRowsOrMatches()
    {
        var directory = Directory.CreateTempSubdirectory("hermes-history-");
        try
        {
            var path = Path.Combine(directory.FullName, "shared.sqlite");
            using var primary = new SessionStore(path, "primary");
            using var other = new SessionStore(path, "other");
            var current = primary.Create().Id;
            var local = primary.Create("Local").Id;
            primary.Append(local, new("user", "public result"));
            var foreign = other.Create("foreign title").Id;
            var row = other.Append(foreign, new("user", "foreign content"));
            ToolResult Execute(object args) => SessionSearch.Execute(primary, current, JsonSerializer.SerializeToElement(args),
                cancellationToken: TestToken);

            foreach (var args in new object[]
            {
                new { session_id = foreign }, new { session_id = "@session:other/" + foreign },
                new { profile = "other", session_id = foreign }, new { session_id = local, around_message_id = row.Sequence },
                new { session_id = "@session:other/" + local, profile = "primary" }
            })
            {
                var response = Execute(args);
                Assert.True(response.IsError);
                Assert.DoesNotContain("foreign", response.Content);
            }
            var browse = Execute(new { });
            Assert.False(browse.IsError);
            Assert.Contains("public result", browse.Content);
            Assert.DoesNotContain("foreign", browse.Content);
            var discovery = Execute(new { query = "foreign" });
            Assert.False(discovery.IsError);
            Assert.Empty(Results(JsonSerializer.Deserialize<JsonElement>(discovery.Content)));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void ArchivedConversationsDisappearFromEveryModeAndFromLineage()
    {
        var id = Chat("Archive", "privateword", "finished");
        var child = _store.BranchBefore(id, _store.Messages(id)[0].Sequence).Id;
        _store.Append(child, new("user", "publicword"));
        _store.Archive(id, true);
        Assert.Equal(child, Id(Assert.Single(Results(Search(new { })))));
        Assert.Empty(Results(Search(new { query = "privateword" })));
        Assert.True(Call(new { session_id = id }).IsError);
        Assert.True(Call(new { session_id = id, query = "privateword" }).IsError);
        Assert.Empty(Results(Search(new { session_id = child, query = "privateword", include_lineage = true })));
        var info = Search(new { session_id = child }).GetProperty("session_meta");
        Assert.Equal(child, info.GetProperty("lineage_root").GetString());
        Assert.False(info.TryGetProperty("parent_session_id", out _));
    }

    [Fact]
    public void OnlyVisibleRedactedTextIsEverProjected()
    {
        var id = _store.Create("Guide " + Secret, "/workspace-private", "model-private").Id;
        _store.SaveDraft(id, "draft-private");
        var rows = _store.AppendBatch(id, [
            new("system", "system-private"),
            new("developer", "developer-private"),
            new("user", "hello " + Secret + "\npassword=unsafe-password\n\u001b[31mred\u001b[0m",
                Attachments: [new("name-private", "text/plain", "bytes-private")]),
            new("assistant", "<think>thinking-private</think>Useful answer", [new("a", "read_file", "arguments-private")],
                Reasoning: "reasoning-private"),
            new("tool", "tool-private", ToolCallId: "a", ToolName: "read_file"),
            new("assistant", "recall-private", [new("b", "session_search", "{}")]),
            new("tool", "echo-private", ToolCallId: "b", ToolName: "session_search"),
            new("assistant", "[CONTEXT COMPACTION — summary-private]"),
            new("assistant", "Done. data:image/png;base64,abcdePRIVATE")
        ]);
        foreach (var args in new object[]
        {
            new { }, new { query = "hello" }, new { session_id = id }, new { session_id = id, query = "Useful" },
            new { session_id = id, around_message_id = rows[2].Sequence }
        })
        {
            var body = Search(args).GetRawText();
            foreach (var value in new[] { "-private", Secret, "unsafe-password", "abcdePRIVATE", "\\u001b", "\\u001B" })
                Assert.DoesNotContain(value, body);
        }
        var result = Search(new { session_id = id });
        Assert.Equal(3, Messages(result).Length);
        Assert.Contains("red", result.GetRawText());
        Assert.Contains("Useful answer", result.GetRawText());
        foreach (var hidden in new[] { Secret, "unsafe-password", "thinking-private", "system-private", "arguments-private" })
            Assert.Empty(Results(Search(new { query = hidden })));
        Assert.True(Call(new { session_id = id, around_message_id = rows[0].Sequence }).IsError);
    }

    [Fact]
    public void ToolTextRequiresExplicitRoleSelectionAndRecallDoesNotEchoItself()
    {
        var id = Chat("Tools", "Hello");
        var item = _store.Append(id, new("tool", "toolkeyword\npassword=unsafe-password", ToolName: "terminal"));
        _store.Append(id, new("tool", "toolkeyword secret echo", ToolName: "session_search"));
        Assert.Empty(Results(Search(new { query = "toolkeyword" })));
        Assert.True(Call(new { session_id = id, around_message_id = item.Sequence }).IsError);
        var selected = Search(new { query = "toolkeyword", role_filter = "tool" });
        var match = Assert.Single(Results(selected));
        Assert.Equal(item.Sequence, Anchor(match));
        Assert.Equal("tool", match.GetProperty("matched_role").GetString());
        Assert.DoesNotContain("unsafe-password", selected.GetRawText());
        Assert.DoesNotContain("secret echo", selected.GetRawText());
        Assert.Single(Messages(match));
        var both = Search(new { session_id = id, role_filter = "user, assistant, tool" });
        Assert.Equal(2, Messages(both).Length);
    }

    [Fact]
    public void OversizeMessagesAreOmittedBeforeAnySnippetCanExposeAPartialSecret()
    {
        var id = Chat("Large", "first", new string('x', 132_000) + " exposeword " + Secret, "last");
        var read = Search(new { session_id = id });
        Assert.Equal("[Large message omitted]", Content(Messages(read)[1]));
        Assert.True(Messages(read)[1].GetProperty("content_truncated").GetBoolean());
        Assert.Empty(Results(Search(new { query = "exposeword" })));
        Assert.DoesNotContain(Secret, read.GetRawText());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"query":"one","query":"two"}""")]
    [InlineData("""{"role_filter":"system"}""")]
    [InlineData("""{"role_filter":"assistant,developer"}""")]
    [InlineData("""{"profile":"other"}""")]
    [InlineData("""{"session_id":"../path"}""")]
    [InlineData("""{"session_id":"@session:x/other/123"}""")]
    [InlineData("""{"after":"2026-02-31"}""")]
    [InlineData("""{"after":"2y"}""")]
    [InlineData("""{"before":"yesterday"}""")]
    [InlineData("""{"after":"2026-07-01","before":"2026-06-01"}""")]
    [InlineData("""{"around_message_id":2}""")]
    [InlineData("""{"sort":"other"}""")]
    [InlineData("""{"detail":"debug"}""")]
    [InlineData("""{"include_lineage":true}""")]
    [InlineData("""{"query":"alpha NOT"}""")]
    [InlineData("""{"query":"OR a"}""")]
    [InlineData("""{"query":"\"unclosed"}""")]
    [InlineData("""{"query":"one two three four five six seven eight nine ten eleven twelve thirteen"}""")]
    [InlineData("""{"query":"*"}""")]
    [InlineData("""{"path":"private"}""")]
    public void InvalidRequestsFailClosed(string json)
    {
        var result = SessionSearch.Execute(_store, _current, JsonSerializer.Deserialize<JsonElement>(json), cancellationToken: TestToken);
        Assert.True(result.IsError);
        Assert.False(JsonSerializer.Deserialize<JsonElement>(result.Content).GetProperty("success").GetBoolean());
        Assert.DoesNotContain("private", result.Content);
    }

    [Fact]
    public void CancellationIsPropagatedAndDoesNotPoisonSubsequentReads()
    {
        var id = Chat("Keep", "restored");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            SessionSearch.Execute(_store, _current, JsonSerializer.SerializeToElement(new { }), cancellationToken: cts.Token));
        Assert.Equal(id, Id(Assert.Single(Results(Search(new { })))));
    }
}
