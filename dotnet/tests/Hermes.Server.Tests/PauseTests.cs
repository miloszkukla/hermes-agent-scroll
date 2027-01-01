using System.Net.Http.Json;
using System.Text.Json;
using Hermes.Application;
using static System.Net.HttpStatusCode;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed partial class PauseTests
{
    internal const string LocalReason = "operator-only issue at repository Cedar";
    internal static void AssertPaused(JsonElement body)
    {
        Assert.Equal("dispatch_paused", body.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(LocalReason, body.GetRawText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PauseBlocksEachGenerationRouteBeforeAnySessionMutation(bool global)
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        string session = await api.NewSessionAsync();
        string path = $"/api/sessions/{session}/chat";
        var before = api.Host.Store.Messages(session);
        var control = new DispatchPause(api.Host.Profile);
        control.Engage(LocalReason, global);
        var details = await api.SendAsync(HttpMethod.Get, "/health/detailed");
        Assert.True(details.GetProperty("dispatch_paused").GetBoolean());
        Assert.DoesNotContain(LocalReason, details.GetRawText());
        Assert.Equal("ok", (await api.SendAsync(HttpMethod.Get, "/health")).GetProperty("status").GetString());
        Assert.DoesNotContain(LocalReason, (await api.SendAsync(HttpMethod.Get, "/v1/models")).GetRawText());

        foreach (var (url, body) in new (string, object)[]
        {
            ("/v1/chat/completions", Chat("a")), ("/v1/chat/completions", Chat("a", true)),
            ("/v1/responses", new { input = "b" }), ("/v1/responses", new { input = "b", stream = true }),
            ("/v1/runs", new { input = "c" }), (path, new { input = "d" }),
            (path + "/stream", new { input = "e" })
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", "candidate");
            using var response = await api.Client.SendAsync(request, Token);
            Assert.Equal(ServiceUnavailable, response.StatusCode);
            Assert.Equal("false", Assert.Single(response.Headers.GetValues("x-should-retry")));
            Assert.False(response.Headers.Contains("X-Hermes-Session-Id"));
            Assert.Null(response.Headers.RetryAfter);
            AssertPaused(await response.Content.ReadFromJsonAsync<JsonElement>(Token));
        }
        Assert.Empty(api.Provider.Calls);
        Assert.Equal(session, Assert.Single(api.Host.Store.List()).Id);
        Assert.Equal(before, api.Host.Store.Messages(session));
        Assert.True(control.Resume(global));
        Assert.False((await api.SendAsync(HttpMethod.Get, "/health/detailed")).GetProperty("dispatch_paused").GetBoolean());
        Assert.Empty(api.Provider.Calls);
        var fresh = await api.SendAsync(HttpMethod.Post, path, new { input = "d" }, retry: "candidate");
        Assert.Equal("completed", fresh.GetProperty("status").GetString());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task StoredReceiptsCanBeReplayedAndReadButCannotStartANewBranch()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        const string path = "/v1/responses";
        var input = new { input = "original" };
        var first = await api.SendAsync(HttpMethod.Post, path, input, retry: "original");
        string id = first.GetProperty("id").GetString()!;
        api.Host.Pause.Engage(LocalReason);
        await api.StopAsync();
        await api.StartAsync();
        var replay = await api.SendAsync(HttpMethod.Post, path, input, retry: "original");
        Assert.Equal(first.GetRawText(), replay.GetRawText());
        var read = await api.SendAsync(HttpMethod.Get, path + "/" + id);
        Assert.Equal(first.GetRawText(), read.GetRawText());
        await api.SendAsync(HttpMethod.Post, path, new { input = "different" }, Conflict, "original");
        AssertPaused(await api.SendAsync(HttpMethod.Post, path, new { previous_response_id = id, input = "new" }, ServiceUnavailable));
        Assert.Single(api.Provider.Calls);
        Assert.Single(api.Host.Store.List());
        await api.SendAsync(HttpMethod.Delete, path + "/" + id);
        await api.SendAsync(HttpMethod.Get, path + "/" + id, expected: NotFound);
    }
}
