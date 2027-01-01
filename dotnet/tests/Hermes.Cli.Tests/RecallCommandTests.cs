using System.Text.Json;
using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class RecallCommandTests
{
    private static (string Id, long Anchor) Seed(CliFixture f)
    {
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        string id = host.CreateChat("Deployment checklist", f.Workspace).Id;
        var rows = host.Store.AppendBatch(id, [
            new("system", "hidden-policy"),
            new("user", "Check the release notes"),
            new("assistant", "Amber launch pending", Reasoning: "hidden-reasoning"),
            new("user", "Run the amber launch checks api_key=synthetic-secret",
                Attachments: [new("hidden-file", "text/plain", "cHJpdmF0ZQ==")]),
            new("assistant", "Tests passed."),
            new("tool", "Tool-only result", ToolName: "read_file"),
            new("tool", "Nested recall payload", ToolName: "session_search"),
            new("user", "Thanks.")
        ]);
        string archived = host.CreateChat("Closed").Id;
        host.Store.Append(archived, new("user", "Archived private message"));
        host.Store.Archive(archived, true);
        return (id, rows[3].Sequence);
    }

    [Fact]
    public async Task DiscoveryBrowseReadAndWindowCommandsShareRealSessionLinksAndMessageIds()
    {
        using var f = new CliFixture();
        var (id, anchor) = Seed(f);
        var browse = (await f.Ok("sessions", "recall", "--json")).Json;
        Assert.Equal("browse", browse.GetProperty("mode").GetString());
        var link = Assert.Single(browse.GetProperty("results").EnumerateArray()).GetProperty("link").GetString()!;
        Assert.Equal("@session:default/" + id, link);
        var search = await f.Ok("sessions", "recall", "\"amber launch\" AND check*", "--after", "24h",
            "--role-filter", "user", "--sort", "newest", "--limit", "3", "--detail", "full", "--json");
        var hit = Assert.Single(search.Json.GetProperty("results").EnumerateArray());
        Assert.Equal(anchor, hit.GetProperty("match_message_id").GetInt64());
        Assert.Equal("user", hit.GetProperty("matched_role").GetString());
        Assert.DoesNotContain("synthetic-secret", search.Out);
        Assert.DoesNotContain("hidden-", search.Out);
        Assert.DoesNotContain("cHJpdmF0ZQ", search.Out);
        var transcript = await f.Ok("sessions", "recall", link, "--json");
        Assert.Equal("read", transcript.Json.GetProperty("mode").GetString());
        Assert.DoesNotContain("Tool-only", transcript.Out);
        Assert.DoesNotContain("Nested recall", transcript.Out);
        Assert.DoesNotContain("hidden-", transcript.Out);
        Assert.DoesNotContain("synthetic-secret", transcript.Out);
        var window = await f.Ok("sessions", "recall", "--session-id", id, "--around-message-id", anchor.ToString(),
            "--window", "1", "--json");
        Assert.Equal("scroll", window.Json.GetProperty("mode").GetString());
        var messages = window.Json.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.True(messages[1].GetProperty("anchor").GetBoolean());
        Assert.Equal(anchor, messages[1].GetProperty("id").GetInt64());
        var toolText = await f.Ok("sessions", "recall", "--session", link, "--roles", "tool");
        Assert.Contains("Tool-only result", toolText.Out);
        Assert.DoesNotContain("Nested recall", toolText.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RecallCanIncludeAncestorsOrExcludeWholeBranchFamilies()
    {
        using var f = new CliFixture();
        var (id, _) = Seed(f);
        string child;
        using (var host = new AgentHost(f.Profile, f.CreateProvider))
        {
            child = host.Store.Branch(id).Id;
            host.Store.Append(id, new("user", "Late correction"));
            host.Store.Append(child, new("user", "Child-only question"));
        }
        var scoped = await f.Ok("sessions", "recall", "--session-id", child, "--query", "correction", "--json");
        Assert.Equal(0, scoped.Json.GetProperty("count").GetInt32());
        var lineage = await f.Ok("sessions", "recall", "--session-id", child, "correction", "--include-lineage", "--json");
        Assert.Equal(id, Assert.Single(lineage.Json.GetProperty("results").EnumerateArray()).GetProperty("session_id").GetString());
        var excluded = await f.Ok("sessions", "recall", "--exclude-session-id", child, "--exclude", id, "--json");
        Assert.Equal(0, excluded.Json.GetProperty("count").GetInt32());
        var plain = await f.Ok("sessions", "search", "correction", "--json");
        Assert.Equal(JsonValueKind.Array, plain.Json.ValueKind);
        Assert.Contains("Late correction", plain.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task InteractiveRecallExcludesTheActiveChatAndDoesNotForwardHistoryToTheModel()
    {
        using var f = new CliFixture();
        var (id, anchor) = Seed(f);
        var result = await f.RunWith($"unique-current-request\n/recall unique-current-request\n" +
            $"/recall amber\n/recall @session:default/{id} #{anchor}\n/quit\n", true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("No matches", result.Out);
        Assert.Contains($"@session:default/{id}", result.Out);
        Assert.Contains($"› #{anchor} user", result.Out);
        Assert.Contains("Tests passed.", result.Out);
        Assert.DoesNotContain("synthetic-secret", result.Out);
        Assert.DoesNotContain("hidden-", result.Out);
        var prompt = Assert.Single(f.Requests);
        Assert.DoesNotContain(prompt.Messages, m => m.Content.Contains("Amber launch"));
    }

    [Theory]
    [InlineData("--session-id", "@session:other/12345678901234567890123456789012")]
    [InlineData("--roles", "system")]
    [InlineData("--around", "0")]
    [InlineData("--window", "21")]
    [InlineData("--limit", "11")]
    [InlineData("--before", "tomorrow")]
    [InlineData("--detail", "unbounded")]
    [InlineData("--continue", "latest")]
    [InlineData("--archived", "private")]
    public async Task InvalidRecallOptionsNeverFallBackToBroadSearch(string flag, string value)
    {
        using var f = new CliFixture();
        Seed(f);
        var result = await f.Run("sessions", "recall", flag, value);
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Out);
        Assert.NotEmpty(result.Error);
        Assert.Empty(f.Requests);
    }
}
