using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class RunSteeringTests
{
    private static async Task<string> StartAsync(ApiFixture api)
    {
        var result = await api.SendAsync(HttpMethod.Post, "/v1/runs", new { input = "hold" }, HttpStatusCode.Accepted);
        await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        return result.GetProperty("run_id").GetString()!;
    }

    [Fact]
    public async Task KeyedCorrectionIsAppliedOnceAndTheStreamReplaysOnEitherSideOfTheMarker()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var caps = await api.SendAsync(HttpMethod.Get, "/v1/capabilities");
        Assert.True(caps.GetProperty("features").GetProperty("run_steer").GetBoolean());
        var id = await StartAsync(api);
        string path = "/v1/runs/" + id;
        const string key = "turn-guidance";
        var body = new { input = "🌎" };
        var corrections = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            api.SendAsync(HttpMethod.Post, path + "/steer", body, retry: key)));
        Assert.All(corrections, correction =>
        {
            Assert.Equal("hermes.run.steer", correction.GetProperty("object").GetString());
            Assert.Equal(id, correction.GetProperty("run_id").GetString());
            Assert.True(correction.GetProperty("accepted").GetBoolean());
        });
        var conflict = await api.SendAsync(HttpMethod.Post, path + "/steer", new { text = "other" },
            HttpStatusCode.Conflict, key);
        Assert.Equal("idempotency_conflict", conflict.GetProperty("error").GetProperty("code").GetString());
        api.Provider.Release.TrySetResult();
        var events = StreamingTests.Parse(await api.Client.GetStringAsync(path + "/events", Token));
        var marker = Assert.Single(events, e => e.GetProperty("event").GetString() == "run.steered");
        Assert.True(marker.GetProperty("accepted").GetBoolean());
        Assert.DoesNotContain("input", marker.GetRawText());
        Assert.Equal("run.completed", events[^1].GetProperty("event").GetString());
        Assert.Equal("hello 🌎", events[^1].GetProperty("output").GetString());
        Assert.Equal(36, events[^1].GetProperty("usage").GetProperty("total_tokens").GetInt32());
        Assert.Equal(2, api.Provider.Calls.Count);
        Assert.Single(api.Provider.Calls.Last(), m => m.Role == "user" && m.Content == "🌎");
        Assert.Empty(api.Provider.ToolLists.SelectMany(tools => tools));
        await api.SendAsync(HttpMethod.Post, path + "/steer", new { input = "late" }, HttpStatusCode.Conflict);

        await api.StopAsync();
        await api.StartAsync();
        var finished = await api.SendAsync(HttpMethod.Get, path);
        Assert.Equal("hello 🌎", finished.GetProperty("output").GetString());
        using var duplicate = new HttpRequestMessage(HttpMethod.Post, path + "/steer") { Content = JsonContent.Create(body) };
        duplicate.Headers.Add("Idempotency-Key", key);
        using var response = await api.Client.SendAsync(duplicate, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("true", response.Headers.GetValues("Idempotency-Replayed").Single());
        int cursor = marker.GetProperty("seq").GetInt32();
        foreach (var seen in new[] { cursor - 1, cursor })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path + "/events");
            request.Headers.Add("Last-Event-ID", seen.ToString());
            using var replay = await api.Client.SendAsync(request, Token);
            var rows = StreamingTests.Parse(await replay.Content.ReadAsStringAsync(Token));
            Assert.Equal(seen < cursor, rows[0].GetProperty("event").GetString() == "run.steered");
            Assert.Equal("holdhello 🌎", string.Concat(rows.Where(r => r.GetProperty("event").GetString() == "message.delta")
                .Select(r => r.GetProperty("delta").GetString())));
            Assert.Equal(events[^1].GetProperty("seq").GetInt32(), rows[^1].GetProperty("seq").GetInt32());
        }
        using var split = new HttpRequestMessage(HttpMethod.Get, path + "/events");
        split.Headers.Add("Last-Event-ID", (events[^1].GetProperty("seq").GetInt32() - 2).ToString());
        using var invalid = await api.Client.SendAsync(split, Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task InputValidationStopAndUnknownIdsNeverStartAnotherTurn()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var id = await StartAsync(api);
        string path = "/v1/runs/" + id;
        foreach (var invalid in new object[]
        {
            new { }, new { text = " " }, new { text = 42 }, new { input = "one", message = "two" },
            new { text = new string('a', 262145) }, new { text = "x", workspace = "/tmp" },
            new { input = new[] { new { type = "image_url", text = "remote" } } }
        })
            await api.SendAsync(HttpMethod.Post, path + "/steer", invalid, HttpStatusCode.BadRequest);

        var session = (await api.SendAsync(HttpMethod.Get, path)).GetProperty("session_id").GetString();
        await api.SendAsync(HttpMethod.Post, $"/v1/runs/{session}/steer", new { text = "other" }, HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Post, path + "/stop");
        var refusal = await api.SendAsync(HttpMethod.Post, path + "/steer", new { text = "late" }, HttpStatusCode.Conflict);
        Assert.Equal("run_not_accepting_steer", refusal.GetProperty("error").GetProperty("code").GetString());
        var events = StreamingTests.Parse(await api.Client.GetStringAsync(path + "/events", Token));
        Assert.DoesNotContain(events, row => row.GetProperty("event").GetString() == "run.steered");
        Assert.Single(api.Provider.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeSessionRunPreservesEachCorrectionWhenTheProviderCombinesInputsOrOmitsDeltas(bool combine)
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var session = await api.NewSessionAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{session}/chat/stream")
        {
            Content = JsonContent.Create(new { input = "hold" })
        };
        using var response = await api.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
        string run = response.Headers.GetValues("X-Hermes-Run-Id").Single();
        await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        string path = $"/v1/runs/{run}/steer";
        if (combine) await api.SendAsync(HttpMethod.Post, path, new { message = "one" });
        await api.SendAsync(HttpMethod.Post, path, new
        {
            text = new[] { new { type = "text", text = "si" }, new { type = "input_text", text = "lent" } }
        });
        api.Provider.Release.TrySetResult();
        var events = StreamingTests.Parse(await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(combine ? 2 : 1, events.Count(e => e.GetProperty("event").GetString() == "run.steered"));
        Assert.Equal(combine ? "hello one\n\nsilent" : "no deltas", events[^2].GetProperty("output").GetString());
        Assert.Equal("done", events[^1].GetProperty("event").GetString());
        Assert.Equal(combine ? "one\n\nsilent" : "silent", api.Provider.Calls.Last()[^1].Content);
        string[] expected = combine ? ["hold", "one", "silent"] : ["hold", "silent"];
        Assert.Equal(expected, api.Host.Store.Messages(session).Where(m => m.Role == "user").Select(m => m.Content));
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public void AdjacentMarkersWaitForWholeUnicodeScalarsAndRespectTheGuidanceBudget()
    {
        var turn = new LiveTurn(new TurnState("run_1", TurnKind.Run, "session", "model", 0), steerable: true);
        turn.Append("a\uD83C");
        for (int i = 0; i < 24; i++) Assert.False(turn.Steer("sent", i.ToString()));
        Assert.Equal(409, Assert.Throws<ApiError>(() => turn.Steer("new", null)).Status);
        Assert.True(turn.Steer("sent", "0"));
        turn.Append("\uDF0E!");
        Assert.Equal("a", turn.Read(0).Chunk);
        for (int i = 1; i <= 24; i++) Assert.True(turn.Read(i).Steered);
        Assert.Equal("🌎!", turn.Read(25).Chunk);
        Assert.Throws<ApiError>(() => turn.AtEnd(27));
        turn.Finish(turn.Snapshot() with { Status = "completed" });
    }
}
