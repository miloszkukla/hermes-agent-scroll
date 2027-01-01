using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class CompressionCommandTests
{
    private static string Seed(CliFixture f)
    {
        using var store = new SessionStore(f.Profile.SessionsPath);
        string id = store.Create("Compression fixture", f.Workspace).Id;
        var rows = new List<ChatMessage>();
        for (int i = 0; i < 10; i++)
        {
            rows.Add(new("user", $"Earlier question {i} " + new string('x', 2100)));
            rows.Add(new("assistant", $"Earlier response {i} " + new string('y', 2700)));
        }
        rows.AddRange([
            new("user", "Protected question"),
            new("assistant", "", [new("call", "read_file", """{"path":"private-source.md"}""")]),
            new("tool", "Protected tool receipt", ToolCallId: "call", ToolName: "read_file"),
            new("assistant", "Protected result"),
            new("user", "Protected follow-up"),
            new("assistant", "Protected answer")
        ]);
        store.AppendBatch(id, rows);
        return id;
    }

    [Fact]
    public async Task ManualPreviewKeepsAllMessagesAndNeverCallsAProvider()
    {
        using var f = new CliFixture();
        string id = Seed(f);
        var preview = await f.Ok("sessions", "compress", id, "here", "--preview", "--json");
        Assert.True(preview.Json.GetProperty("preview").GetBoolean());
        Assert.Equal(2, preview.Json.GetProperty("keepLast").GetInt32());
        Assert.True(preview.Json.GetProperty("changed").GetBoolean());
        Assert.DoesNotContain("Earlier question", preview.Out);
        Assert.DoesNotContain("Protected", preview.Out);
        Assert.Equal(preview.Out, (await f.Ok("session", "compact", id, "--keep", "2", "--dry-run", "--json")).Out);
        var slash = await f.RunWith("/compress --preview here 2\n/compact --keep 3 --preview\n/quit\n",
            true, "chat", "-r", id);
        Assert.Equal(2, slash.Out.Split("Local preview only").Length - 1);
        using var store = new SessionStore(f.Profile.SessionsPath);
        Assert.Equal(26, store.ActiveMessages(id).Count);
        Assert.Equal(0, store.Usage().Requests);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SavedSummaryLeavesRecentExchangesAndCompleteToolReceiptsInActiveHistory()
    {
        using var f = new CliFixture();
        string id = Seed(f);
        f.Answer = (_, _) => Task.FromResult(new ChatMessage("assistant", "## Earlier work\nSaved prior findings."));
        Assert.NotEqual(0, (await f.Run("sessions", "compress", id)).Code);
        Assert.Empty(f.Requests);
        await f.Ok("sessions", "model", id, "--model", f.Profile.Load().Model, "--yes");
        var compact = await f.Ok("sessions", "compress", id, "--keep", "2", "--json");
        Assert.True(compact.Json.GetProperty("changed").GetBoolean());
        Assert.False(compact.Json.GetProperty("preview").GetBoolean());
        var summary = Assert.Single(Assert.Single(f.Requests).Messages);
        Assert.DoesNotContain("Protected tool receipt", summary.Content);
        using var store = new SessionStore(f.Profile.SessionsPath);
        var full = store.Messages(id);
        var active = store.ActiveMessages(id);
        Assert.Equal(26, full.Count);
        Assert.Equal(7, active.Count);
        Assert.Contains("Saved prior findings", active[0].Content);
        Assert.Equal(full.TakeLast(6).Select(m => m.Sequence), active.Skip(1).Select(m => m.Sequence));
        Assert.Equal("call", Assert.Single(active[2].ToolCalls!).Id);
        Assert.Equal("call", active[3].ToolCallId);
        Assert.Equal(1, store.Usage().Requests);
        var report = await f.Ok("context", id, "--json");
        Assert.Equal(1, report.Json.GetProperty("compressions").GetInt32());
        Assert.Equal(20, report.Json.GetProperty("compactedMessages").GetInt32());
    }

    [Theory]
    [InlineData("--keep", "0")]
    [InlineData("--keep", "101")]
    [InlineData("here", "bad")]
    [InlineData("here", "3", "--keep", "2")]
    [InlineData("--preview", "--apply")]
    [InlineData("--aggressive")]
    [InlineData("--session", "other")]
    public async Task BadManualCutsDoNotAlterHistory(params string[] args)
    {
        using var f = new CliFixture();
        string id = Seed(f);
        Assert.Equal(2, (await f.Run(["sessions", "compress", id, .. args])).Code);
        Assert.Empty(f.Requests);
        using var store = new SessionStore(f.Profile.SessionsPath);
        Assert.Equal(26, store.ActiveMessages(id).Count);
    }
}
