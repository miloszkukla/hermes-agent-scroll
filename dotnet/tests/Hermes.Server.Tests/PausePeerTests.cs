using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Hermes.Server.Tests;

public sealed partial class A2aRouteTests
{
    [Fact]
    public async Task PausedPeersCanReplayIdenticalIdsAndReadResultsWithoutAdmittingNewTasks()
    {
        await _api.StartAsync(a2aConfig: Config);
        var original = Message("old", "first question");
        var first = (await Rpc(Alice, "SendMessage", original)).GetProperty("result").GetProperty("task");
        string id = first.GetProperty("id").GetString()!;
        _api.Host.Pause.Engage(PauseTests.LocalReason);
        var replay = (await Rpc(Alice, "message/send", original)).GetProperty("result");
        Assert.Equal(id, replay.GetProperty("id").GetString());
        var read = (await Rpc(Alice, "GetTask", new { id })).GetProperty("result");
        Assert.Equal(id, read.GetProperty("id").GetString());
        Assert.DoesNotContain(PauseTests.LocalReason, read.GetRawText());
        var conflict = await Rpc(Alice, "SendMessage", Message("old", "different"));
        Assert.Equal(-32602, conflict.GetProperty("error").GetProperty("code").GetInt32());
        foreach (var method in new[] { "SendMessage", "message/send", "SendStreamingMessage", "message/stream" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/a2a");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Alice);
            request.Content = JsonContent.Create(new { jsonrpc = "2.0", method, id = 42, @params = Message("new", "later") });
            using var response = await _api.Client.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            PauseTests.AssertPaused(await response.Content.ReadFromJsonAsync<JsonElement>(Token));
        }
        Assert.Single(_api.Provider.Calls);
        Assert.True(_api.Host.Pause.Resume());
        var resumed = (await Rpc(Alice, "SendMessage", Message("new", "later"))).GetProperty("result").GetProperty("task");
        Assert.Equal("TASK_STATE_COMPLETED", resumed.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal(2, _api.Provider.Calls.Count);
    }
}
