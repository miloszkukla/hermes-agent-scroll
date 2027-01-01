using System.Text;
using System.Text.Json;
using Hermes.Core;
using Hermes.Gateway;
using Microsoft.Data.Sqlite;

namespace Hermes.SessionServer.Tests;

public sealed class TranscriptPagingTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static Task<JsonElement> Page(GatewayClient client, string id, string order = "latest", string? cursor = null, int limit = 2) =>
        client.RequestAsync("session.transcript", new { session_id = id, order, cursor, limit }, Token);

    static Task<JsonElement> Resume(GatewayClient client, string id) =>
        client.RequestAsync("session.resume", new { session_id = id, omit_messages = true, source = "desktop" }, Token);

    static string? Next(JsonElement page) => page.GetProperty("next_cursor").GetString();
    static string Anchor(JsonElement snapshot) => snapshot.GetProperty("transcript_cursor").GetString()!;
    static string[] Text(JsonElement page) =>
        page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("text").GetString()!).ToArray();

    static void ChangeRow(LocalApi api, long row, string change)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = api.Host.Profile.SessionsPath, Pooling = false
        }.ToString());
        db.Open();
        using var edit = db.CreateCommand();
        edit.CommandText = $"UPDATE messages SET {change} WHERE id=$row";
        edit.Parameters.AddWithValue("$row", row);
        Assert.Equal(1, edit.ExecuteNonQuery());
    }

    [Fact]
    public async Task BothDirectionsSkipPrivateRowsAndKeepStableBoundariesAcrossAppendsAndCompaction()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var runtime = await viewer.RequestAsync("runtime.describe", new { }, Token);
        Assert.Contains("session-transcript-v1", runtime.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
        var id = api.Registry.Create().Id;
        var store = api.Host.Store;
        var rows = store.AppendBatch(id, [
            new("system", "private context"), new("user", "one"), new("assistant", "two"),
            new("developer", "private prompt"), new("user", "three"), new("assistant", "four")
        ]);
        var oldest = await Page(viewer, id, "oldest");
        var latest = await Page(viewer, id);
        Assert.True(oldest.GetProperty("reset").GetBoolean());
        Assert.True(latest.GetProperty("reset").GetBoolean());
        Assert.Equal(["one", "two"], Text(oldest));
        Assert.Equal(["three", "four"], Text(latest));
        store.Compact(id, rows[2].Sequence, new("system", "private summary"));
        store.Append(id, new("user", "five"));
        var back = await Page(viewer, id, cursor: Next(latest));
        Assert.False(back.GetProperty("reset").GetBoolean());
        Assert.Equal(["one", "two"], Text(back));
        Assert.Null(Next(back));
        var forward = await Page(viewer, id, "oldest", Next(oldest), 5);
        Assert.False(forward.GetProperty("reset").GetBoolean());
        Assert.Equal(["three", "four", "five"], Text(forward));
        var poll = await Page(viewer, id, "oldest", Next(forward));
        Assert.Empty(Text(poll));
        Assert.NotNull(Next(poll));
        Assert.Equal(Next(forward), Next(poll));
        store.Append(id, new("assistant", "six"));
        Assert.Equal(["six"], Text(await Page(viewer, id, "oldest", Next(poll))));
        var live = await viewer.RequestAsync("session.list", new { scope = "live" }, Token);
        Assert.Empty(live.GetProperty("sessions").EnumerateArray());
        var denied = await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.RequestAsync("prompt.submit",
            new { session_id = id, text = "unmounted" }, Token));
        Assert.Equal("not_attached", denied.Message);
        var snapshot = await Resume(viewer, id);
        Assert.DoesNotContain("private", snapshot.GetRawText());
        Assert.False(snapshot.TryGetProperty("draft", out _));
        Assert.Equal(6, snapshot.GetProperty("message_count").GetInt32());
        Assert.Empty(snapshot.GetProperty("messages").EnumerateArray());
        Assert.True(snapshot.GetProperty("messages_omitted").GetBoolean());
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task ResumeAnchorFreezesEvenAnEmptyTailWhileOldestCursorPollsForAppends()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var id = api.Registry.Create().Id;
        var poll = await Page(viewer, id, "oldest");
        Assert.NotNull(Next(poll));
        var empty = await Resume(viewer, id);
        Assert.Equal(0, empty.GetProperty("message_count").GetInt32());
        api.Host.Store.Append(id, new("user", "first"));
        var baseline = await Page(viewer, id, cursor: Anchor(empty));
        Assert.False(baseline.GetProperty("reset").GetBoolean());
        Assert.Empty(Text(baseline));
        Assert.Null(Next(baseline));
        var updated = await Page(viewer, id, "oldest", Next(poll));
        Assert.False(updated.GetProperty("reset").GetBoolean());
        Assert.Equal(["first"], Text(updated));
        var mounted = await Resume(viewer, id);
        api.Host.Store.Append(id, new("assistant", "second"));
        var frozen = await Page(viewer, id, cursor: Anchor(mounted));
        Assert.False(frozen.GetProperty("reset").GetBoolean());
        Assert.Equal(["first"], Text(frozen));
        Assert.Null(Next(frozen));
        Assert.Equal(["first", "second"], Text(await Page(viewer, id)));
    }

    [Fact]
    public async Task PagingAndSummaryNeverDeserializeAnUnrelatedDamagedRow()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var id = api.Registry.Create().Id;
        var rows = api.Host.Store.AppendBatch(id, [new("user", "first"), new("assistant", "damaged"), new("user", "latest")]);
        ChangeRow(api, rows[1].Sequence, "attachments='broken json'");
        Assert.Throws<JsonException>(() => api.Host.Store.Messages(id));
        var latest = await viewer.ResumeRecentAsync(id, 1, Token);
        Assert.Equal("latest", Assert.Single(latest.Messages).Content);
        Assert.NotNull(latest.OlderCursor);
        Assert.Equal(["first"], Text(await Page(viewer, id, "oldest", limit: 1)));
        Assert.Equal(3, (await Resume(viewer, id)).GetProperty("message_count").GetInt32());
        Assert.Empty((await viewer.ResumeSummaryAsync(id, Token)).Messages);
    }

    [Fact]
    public async Task InvalidAndForeignCursorsNeverSelectAnotherChatOrBypassTheRegistry()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var id = api.Registry.Create().Id;
        api.Host.Store.AppendBatch(id, [new("user", "one"), new("assistant", "two")]);
        var other = api.Registry.Branch(id).Id;
        var cursor = Next(await Page(viewer, id, limit: 1))!;
        var anchor = Anchor(await Resume(viewer, id));
        foreach (var value in new[] { cursor, anchor })
        {
            Assert.Equal("invalid_params", (await Assert.ThrowsAsync<GatewayRpcException>(
                () => Page(viewer, other, cursor: value))).Message);
            Assert.Equal("invalid_params", (await Assert.ThrowsAsync<GatewayRpcException>(
                () => Page(viewer, id, "oldest", value))).Message);
        }
        foreach (var value in new[] { "", "0", "p-5.bad", cursor + "x", new string('z', 1024) })
            await Assert.ThrowsAsync<GatewayRpcException>(() => Page(viewer, id, cursor: value));
        object[] invalid =
        [
            new { session_id = id, limit = 0 }, new { session_id = id, limit = 501 },
            new { session_id = id, limit = "1" }, new { session_id = id, order = "descending" },
            new { session_id = id, inline_images = true }, new { session_id = id, subagent_id = other },
            new { session_id = id, profile = "different" }
        ];
        foreach (var request in invalid)
            await Assert.ThrowsAsync<GatewayRpcException>(() => viewer.RequestAsync("session.transcript", request, Token));
        var foreign = api.Host.Store.Create(apiManaged: true);
        foreach (var unowned in new[] { foreign.Id, api.Host.CreateChat().Id })
            Assert.Equal("not_found", (await Assert.ThrowsAsync<GatewayRpcException>(() => Page(viewer, unowned))).Message);
        api.Host.Store.SetWorkspace(id, api.Workspace);
        await Assert.ThrowsAsync<GatewayRpcException>(() => Page(viewer, id, cursor: anchor));
        await Assert.ThrowsAsync<GatewayRpcException>(() => Resume(viewer, id));
        Assert.Empty(api.Provider.Calls);
    }

    [Theory]
    [InlineData("latest", "three")]
    [InlineData("oldest", "one")]
    public async Task ARemovedBoundaryRestartsAtTheRequestedEnd(string order, string expected)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var id = api.Registry.Create().Id;
        var rows = api.Host.Store.AppendBatch(id, [new("user", "one"), new("assistant", "two"), new("user", "three")]);
        var cursor = Next(await Page(viewer, id, order))!;
        var mount = await viewer.ResumeRecentAsync(id, 2, Token);
        ChangeRow(api, rows[1].Sequence, "visible=0");
        var reset = await Page(viewer, id, order, cursor, 1);
        Assert.True(reset.GetProperty("reset").GetBoolean());
        Assert.Equal([expected], Text(reset));
        var stale = await viewer.ReadOlderAsync(mount.OlderCursor!, Token);
        Assert.True(stale.Reset);
        Assert.Empty(stale.Messages);
        Assert.Null(stale.OlderCursor);
        Assert.Equal(["one", "three"], (await viewer.ResumeRecentAsync(id, 2, Token)).Messages.Select(m => m.Content));
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("oldest")]
    public async Task EscapedWireBytesAndStoredBytesAreBoundedWithoutDroppingTheNextRow(string order)
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var id = api.Registry.Create().Id;
        var encoded = new string('&', 65_535) + "🔎" + new string('&', 300_000);
        var pair = new string('界', 180_000);
        var stored = api.Host.Store.AppendBatch(id, [
            new("user", "start"), new("assistant", encoded, Reasoning: "excluded on preview"),
            new("user", pair), new("assistant", pair), new("user", new string('x', 2_100_000)), new("assistant", "end")
        ]);
        api.Registry.RecordInput(id, stored[4].Sequence, "receipt");
        var ids = new List<long>();
        var previews = new List<long>();
        string? cursor = null;
        for (int i = 0; i <= stored.Count; i++)
        {
            var page = await Page(viewer, id, order, cursor, 500);
            Assert.True(Encoding.UTF8.GetByteCount(page.GetRawText()) <= 2 * 1024 * 1024);
            Assert.DoesNotContain("excluded on preview", page.GetRawText());
            var rows = page.GetProperty("rows").EnumerateArray().ToArray();
            if (rows.Length == 0)
            {
                Assert.Equal("oldest", order);
                Assert.Equal(cursor, Next(page));
                break;
            }
            var sequences = rows.Select(r => r.GetProperty("row_id").GetInt64()).ToArray();
            if (order == "latest") ids.InsertRange(0, sequences);
            else ids.AddRange(sequences);
            foreach (var row in rows.Where(row => row.TryGetProperty("truncated", out var flag) && flag.GetBoolean()))
            {
                previews.Add(row.GetProperty("row_id").GetInt64());
                Assert.DoesNotContain('�', row.GetProperty("text").GetString()!);
                Assert.True(row.GetProperty("timestamp").GetDouble() > 0);
                if (row.GetProperty("role").GetString() == "user")
                    Assert.Equal("receipt", row.GetProperty("display_metadata").GetProperty("submission_id").GetString());
            }
            Assert.NotEqual(cursor, Next(page));
            cursor = Next(page);
            if (cursor == null) break;
        }
        Assert.Equal(stored.Select(m => m.Sequence), ids);
        Assert.Equal([stored[1].Sequence, stored[4].Sequence], previews.Order());
        var recent = await viewer.ResumeRecentAsync(id, 1, Token);
        Assert.Equal("end", Assert.Single(recent.Messages).Content);
        var earlier = await viewer.ReadOlderAsync(recent.OlderCursor!, Token);
        Assert.Equal(stored[4].Sequence, Assert.Single(earlier.PreviewSequences));
        Assert.Equal("receipt", earlier.SubmissionIds[stored[4].Sequence]);
    }

    [Fact]
    public async Task PageScopeSurvivesOwnerRestartAndOldOffsetCursorsRequireARefresh()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        var id = api.Registry.Create().Id;
        api.Host.Store.AppendBatch(id, [new("user", "one"), new("assistant", "two")]);
        var oldKey = Wire.Digest(new { api.Registry.ProfileId, Id = id, order = "latest" });
        var legacy = "1." + Wire.Digest(new { key = oldKey, offset = 1 })[..24];
        string cursor;
        await using (var first = await api.ConnectAsync())
            cursor = Next(await Page(first, id, limit: 1))!;
        await api.StartAsync();
        await using var viewer = await api.ConnectAsync();
        var older = await Page(viewer, id, cursor: cursor, limit: 1);
        Assert.False(older.GetProperty("reset").GetBoolean());
        Assert.Equal(["one"], Text(older));
        var refreshed = await Page(viewer, id, cursor: legacy, limit: 1);
        Assert.True(refreshed.GetProperty("reset").GetBoolean());
        Assert.Equal(["two"], Text(refreshed));
    }
}
