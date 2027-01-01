using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class StreamingTests
{
    private static TimeSpan Budget => TimeSpan.FromSeconds(15);

    [Fact]
    public void StreamPreservesUnicodeAcrossSplitProviderTokens()
    {
        var state = new TurnState("run_1", TurnKind.Run, "session", "model", 0);
        var run = new LiveTurn(state);
        run.Append("visible\uD83C");
        var first = run.Read(0);
        Assert.Equal("visible", first.Chunk);
        Assert.Empty(run.Read(first.Chunk.Length).Chunk);
        run.Append("\uDF0E!");
        Assert.True(first.Changed.IsCompletedSuccessfully);
        Assert.Equal("🌎!", run.Read(first.Chunk.Length).Chunk);
    }

    [Fact]
    public async Task ChatStreamsBeforeCompletionAndBusySessionRejectsAnotherTurn()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(Chat("hold", true))
        };
        using var response = await api.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        string session = response.Headers.GetValues("X-Hermes-Session-Id").Single();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Token));
        string? role = await reader.ReadLineAsync(Token).AsTask().WaitAsync(Budget, Token);
        Assert.StartsWith("data: ", role);
        Assert.Contains("assistant", role);
        Assert.Equal("", await reader.ReadLineAsync(Token));
        string? first = await reader.ReadLineAsync(Token).AsTask().WaitAsync(Budget, Token);
        Assert.Contains("hello ", first);
        Assert.False(api.Provider.Release.Task.IsCompleted);
        await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("other"),
            HttpStatusCode.Conflict, session: session);
        await api.SendAsync(HttpMethod.Delete, "/api/sessions/" + session, expected: HttpStatusCode.Conflict);
        Assert.Single(api.Provider.Calls);
        api.Provider.Release.TrySetResult();
        var rest = await reader.ReadToEndAsync(Token).WaitAsync(Budget, Token);
        Assert.Contains("\"content\":\"hold\"", rest);
        Assert.Contains("\"finish_reason\":\"stop\"", rest);
        Assert.Contains("\"total_tokens\":18", rest);
        Assert.EndsWith("data: [DONE]\n\n", rest);
    }

    [Fact]
    public async Task DisconnectCancelsForegroundOnlyAndKeyedReplayCanRejoin()
    {
        foreach (bool keyed in new[] { false, true })
        {
            await using var api = new ApiFixture();
            await api.StartAsync();
            using (var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 }))
            {
                client.BaseAddress = api.Client.BaseAddress;
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
                using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
                {
                    Content = JsonContent.Create(Chat("hold", true))
                };
                if (keyed) request.Headers.Add("Idempotency-Key", "stay-live");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await api.Provider.Paused.Task.WaitAsync(Budget, Token);
            }
            if (!keyed)
                await api.Provider.Cancelled.Task.WaitAsync(Budget, Token);
            else
            {
                var retry = api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("hold"), retry: "stay-live");
                api.Provider.Release.TrySetResult();
                var response = await retry.WaitAsync(Budget, Token);
                Assert.Equal("hello hold", response.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
                Assert.False(api.Provider.Cancelled.Task.IsCompleted);
            }
            Assert.Single(api.Provider.Calls);
        }
    }

    [Fact]
    public async Task NativeSessionStreamFillsInProvidersWithoutDeltas()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var id = await api.NewSessionAsync();
        using var response = await api.Client.PostAsJsonAsync($"/api/sessions/{id}/chat/stream", new { input = "silent" }, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = Parse(await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(["run.started", "message.started", "assistant.delta", "assistant.completed", "run.completed", "done"],
            events.Select(e => e.GetProperty("event").GetString()));
        Assert.Equal(Enumerable.Range(1, events.Length), events.Select(e => e.GetProperty("seq").GetInt32()));
        Assert.All(events, e => Assert.Equal(id, e.GetProperty("session_id").GetString()));
        Assert.Equal("no deltas", events[2].GetProperty("delta").GetString());
        Assert.Equal("no deltas", events[3].GetProperty("content").GetString());
        string run = response.Headers.GetValues("X-Hermes-Run-Id").Single();
        Assert.Equal(run, events[0].GetProperty("run_id").GetString());
        var saved = await api.SendAsync(HttpMethod.Get, "/v1/runs/" + run);
        Assert.Equal("no deltas", saved.GetProperty("output").GetString());
        var replay = Parse(await api.Client.GetStringAsync($"/v1/runs/{run}/events", Token));
        Assert.Equal("message.delta", replay[1].GetProperty("event").GetString());
        Assert.Equal("run.completed", replay[^1].GetProperty("event").GetString());
    }

    [Fact]
    public async Task FailureFramesAndErrorsNeverEchoProviderExceptions()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var failure = await api.SendAsync(HttpMethod.Post, "/v1/chat/completions", Chat("fail"), HttpStatusCode.BadGateway);
        Assert.DoesNotContain("unsafe-fixture-key", failure.GetRawText());
        using var response = await api.Client.PostAsJsonAsync("/v1/chat/completions", Chat("fail", true), Token);
        string frames = await response.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("unsafe-fixture-key", frames);
        Assert.Contains("\"finish_reason\":\"error\"", frames);
        Assert.EndsWith("data: [DONE]\n\n", frames);
    }

    [Fact]
    public async Task StoppingDetachedRunCancelsProviderAndRetainsFinalReceipt()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var receipt = await api.SendAsync(HttpMethod.Post, "/v1/runs", new { input = "hold" }, HttpStatusCode.Accepted);
        await api.Provider.Paused.Task.WaitAsync(Budget, Token);
        string path = "/v1/runs/" + receipt.GetProperty("run_id").GetString();
        var active = await api.SendAsync(HttpMethod.Get, path);
        Assert.Equal("running", active.GetProperty("status").GetString());
        Assert.Equal("hello ", active.GetProperty("output").GetString());
        await api.SendAsync(HttpMethod.Post, path + "/stop");
        await api.Provider.Cancelled.Task.WaitAsync(Budget, Token);
        var events = Parse(await api.Client.GetStringAsync(path + "/events", Token));
        Assert.Equal("run.cancelled", events.Last().GetProperty("event").GetString());
        await api.StopAsync();
        await api.StartAsync();
        var cancelled = await api.SendAsync(HttpMethod.Get, path);
        Assert.Equal("cancelled", cancelled.GetProperty("status").GetString());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task DetachedRunsReplayFromEventIdAfterDisconnect()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var receipt = await api.SendAsync(HttpMethod.Post, "/v1/runs", new { input = "hold" }, HttpStatusCode.Accepted);
        string path = "/v1/runs/" + receipt.GetProperty("run_id").GetString() + "/events";
        int cursor;
        using (var stream = await api.Client.GetStreamAsync(path, Token))
        using (var reader = new StreamReader(stream))
        {
            Assert.Equal("id: 1", await reader.ReadLineAsync(Token));
            Assert.Contains("run.started", await reader.ReadLineAsync(Token));
            Assert.Equal("", await reader.ReadLineAsync(Token));
            string? line = await reader.ReadLineAsync(Token).AsTask().WaitAsync(Budget, Token);
            Assert.StartsWith("id: ", line);
            cursor = int.Parse(line![4..]);
            Assert.Contains("hello ", await reader.ReadLineAsync(Token));
        }
        api.Provider.Release.TrySetResult();
        using var reconnect = new HttpRequestMessage(HttpMethod.Get, path);
        reconnect.Headers.Add("Last-Event-ID", cursor.ToString());
        using var response = await api.Client.SendAsync(reconnect, Token);
        var events = Parse(await response.Content.ReadAsStringAsync(Token));
        Assert.Equal("hold", events[0].GetProperty("delta").GetString());
        Assert.Equal("run.completed", events[^1].GetProperty("event").GetString());
        Assert.Equal("hello hold", events[^1].GetProperty("output").GetString());
        using var finished = new HttpRequestMessage(HttpMethod.Get, path);
        finished.Headers.Add("Last-Event-ID", events[^1].GetProperty("seq").ToString());
        using var end = await api.Client.SendAsync(finished, Token);
        Assert.Equal(HttpStatusCode.NoContent, end.StatusCode);
    }

    [Fact]
    public async Task ServerShutdownDrainsActiveWorkersAndPersistsCancellation()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var receipt = await api.SendAsync(HttpMethod.Post, "/v1/runs", new { input = "hold" }, HttpStatusCode.Accepted);
        await api.Provider.Paused.Task.WaitAsync(Budget, Token);
        await api.StopAsync();
        Assert.True(api.Provider.Cancelled.Task.IsCompletedSuccessfully);
        await api.StartAsync();
        var previous = await api.SendAsync(HttpMethod.Get, "/v1/runs/" + receipt.GetProperty("run_id").GetString());
        Assert.Equal("cancelled", previous.GetProperty("status").GetString());
    }

    internal static JsonElement[] Parse(string stream) => stream.Split('\n')
        .Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonElement.Parse(line[6..])).ToArray();
}
