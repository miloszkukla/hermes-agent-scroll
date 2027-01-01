using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class ResponseTests
{
    [Fact]
    public async Task StoredResponseCanBeRetrievedBranchedAndDeleted()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        const string route = "/v1/responses";
        var first = await api.SendAsync(HttpMethod.Post, route, new { input = "base", instructions = "Metric units" });
        string id = first.GetProperty("id").GetString()!;
        Assert.StartsWith("resp_", id);
        Assert.Equal("completed", first.GetProperty("status").GetString());
        Assert.Equal("hello base", first.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(18, first.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        string chat = Assert.Single(api.Host.Store.List()).Id;
        await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("later unrelated"), session: chat);
        await api.StopAsync();
        await api.StartAsync();

        var replay = await api.SendAsync(HttpMethod.Get, route + "/" + id);
        Assert.Equal(first.GetRawText(), replay.GetRawText());
        var next = await api.SendAsync(HttpMethod.Post, route, new { previous_response_id = id, input = "branch" });
        Assert.Equal("hello branch", next.GetProperty("output_text").GetString());
        var fork = api.Provider.Calls.Last();
        Assert.Contains("Metric units", fork[0].Content);
        Assert.Equal(["base", "hello base", "branch"], fork.Skip(1).Select(m => m.Content));
        Assert.Equal(chat, api.Host.Store.List().Single(x => x.ParentId != null).ParentId);
        await api.SendAsync(HttpMethod.Delete, route + "/" + id);
        await api.SendAsync(HttpMethod.Get, route + "/" + id, expected: HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Post, route, new { previous_response_id = id, input = "gone" },
            HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Get, route + "/" + next.GetProperty("id").GetString());
    }

    [Fact]
    public async Task ResponseStreamHasOrderedTypedEventsAndCompleteOutput()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        using var response = await api.Client.PostAsJsonAsync("/v1/responses",
            new
            {
                stream = true,
                input = new[] { new { role = "user", content = new[] { new { type = "input_text", text = "world" } } } }
            }, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = StreamingTests.Parse(await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(Enumerable.Range(0, events.Length), events.Select(e => e.GetProperty("sequence_number").GetInt32()));
        Assert.Equal("response.created", events[0].GetProperty("type").GetString());
        Assert.Equal("response.output_item.added", events[1].GetProperty("type").GetString());
        string text = string.Concat(events.Where(e => e.GetProperty("type").GetString() == "response.output_text.delta")
            .Select(e => e.GetProperty("delta").GetString()));
        Assert.Equal("hello world", text);
        Assert.Equal("response.completed", events[^1].GetProperty("type").GetString());
        Assert.Equal(text, events[^1].GetProperty("response").GetProperty("output_text").GetString());
    }

    [Fact]
    public async Task SessionDeletionAlsoRemovesItsResponseAndRunReceipts()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        string session = await api.NewSessionAsync();
        var result = await api.SendAsync(HttpMethod.Post, "/v1/responses", new { input = "hello" }, session: session);
        var run = await api.SendAsync(HttpMethod.Post, "/v1/runs", new { input = "thanks", session_id = session },
            HttpStatusCode.Accepted);
        string path = "/v1/runs/" + run.GetProperty("run_id").GetString();
        await api.Client.GetStringAsync(path + "/events", Token);
        await api.SendAsync(HttpMethod.Delete, "/api/sessions/" + session);
        await api.SendAsync(HttpMethod.Get, path, expected: HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Get, "/v1/responses/" + result.GetProperty("id").GetString(),
            expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task StoreFalseDisablesRetrievalAndRetryLedger()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var data = new { input = "one shot", store = false };
        var result = await api.SendAsync(HttpMethod.Post, "/v1/responses", data);
        await api.SendAsync(HttpMethod.Get, "/v1/responses/" + result.GetProperty("id").GetString(),
            expected: HttpStatusCode.NotFound);
        await api.SendAsync(HttpMethod.Post, "/v1/responses", data, HttpStatusCode.BadRequest, retry: "attempt");
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task IdempotencyJoinsActiveTurnRejectsConflictsAndReplaysAcrossRestarts()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        const string route = "/v1/runs";
        const string retry = "idempotent-1";
        var input = new { input = "hold" };
        var original = await api.SendAsync(HttpMethod.Post, route, input, HttpStatusCode.Accepted, retry);
        await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        string id = original.GetProperty("run_id").GetString()!;
        var concurrent = await api.SendAsync(HttpMethod.Post, route, input, HttpStatusCode.Accepted, retry);
        Assert.Equal(id, concurrent.GetProperty("run_id").GetString());
        Assert.True(concurrent.GetProperty("replayed").GetBoolean());
        var conflict = await api.SendAsync(HttpMethod.Post, route, new { input = "different" }, HttpStatusCode.Conflict, retry);
        Assert.Equal("idempotency_conflict", conflict.GetProperty("error").GetProperty("code").GetString());
        api.Provider.Release.TrySetResult();
        await api.Client.GetStringAsync(route + "/" + id + "/events", Token);
        await api.StopAsync();
        await api.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(input) };
        request.Headers.Add("Idempotency-Key", retry);
        using var replayed = await api.Client.SendAsync(request, Token);
        Assert.Equal("true", replayed.Headers.GetValues("Idempotency-Replayed").Single());
        var receipt = await replayed.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("completed", receipt.GetProperty("status").GetString());
        Assert.Equal(id, receipt.GetProperty("run_id").GetString());
        Assert.Single(api.Provider.Calls);
        Assert.Single(api.Host.Store.List());
    }

    [Fact]
    public async Task InterruptedDurableAdmissionIsMarkedFailedWithoutExecuting()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        string session = await api.NewSessionAsync();
        await api.StopAsync();
        using (var ledger = new TurnLedger(api.Host.Profile.Home))
            ledger.Admit(new TurnState("run_uncertain", TurnKind.Run, session, "hermes-agent",
                DateTimeOffset.UtcNow.ToUnixTimeSeconds()), null, null);
        await api.StartAsync();
        var state = await api.SendAsync(HttpMethod.Get, "/v1/runs/run_uncertain");
        Assert.Equal("failed", state.GetProperty("status").GetString());
        Assert.Contains("restarted", state.GetProperty("error").GetString());
        Assert.Empty(api.Provider.Calls);
    }
}
