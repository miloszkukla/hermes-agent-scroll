using System.Net;
using Hermes.Gateway;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class RewindTests
{
    private const string Route = "/v1/chat/completions";

    [Fact]
    public async Task GatewayCutRejectsThePriorHttpHistoryWithoutInvalidatingAnIdempotentReplay()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        string id = await api.NewSessionAsync();
        await api.SendAsync(HttpMethod.Post, Route, Chat("first"), session: id);
        var original = await api.SendAsync(HttpMethod.Post, Route, Chat("second"), retry: "second-request", session: id);
        await using var owner = new GatewayClient();
        await owner.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
        await owner.ResumeAsync(id, cancellationToken: Token);
        var selected = await owner.PrepareRewindAsync(id, cancellationToken: Token);
        Assert.NotNull(selected);
        Assert.Equal("second", selected.Text);
        var result = await owner.RewindAsync(selected, Token);
        Assert.Equal(2, result.RewoundCount);
        Assert.Equal(["first"], result.Snapshot.Messages.Where(m => m.Role == "user").Select(m => m.Content));
        var stale = new
        {
            model = "hermes-agent",
            messages = new[]
            {
                new { role = "user", content = "first" }, new { role = "assistant", content = "hello first" },
                new { role = "user", content = "second" }, new { role = "assistant", content = "hello second" },
                new { role = "user", content = "third" }
            }
        };
        await api.SendAsync(HttpMethod.Post, Route, stale, HttpStatusCode.Conflict, session: id);
        var replay = await api.SendAsync(HttpMethod.Post, Route, Chat("second"), retry: "second-request", session: id);
        Assert.Equal(original.GetProperty("id").GetString(), replay.GetProperty("id").GetString());
        Assert.Equal(2, api.Provider.Calls.Count);
        await api.SendAsync(HttpMethod.Post, Route, Chat("third"), session: id);
        Assert.Equal(["first", "third"], api.Provider.Calls.Last().Where(m => m.Role == "user").Select(m => m.Content));
        Assert.DoesNotContain(api.Provider.Calls.Last(), message => message.Content.Contains("second", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnHttpOwnerAndItsQueuedFollowerFenceTheGatewayRewind()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var id = await api.NewSessionAsync();
        await api.SendAsync(HttpMethod.Post, Route, Chat("retained"), session: id);
        await using var gateway = new GatewayClient();
        await gateway.ConnectNativeAsync(api.Client.BaseAddress!, Key, Token);
        await gateway.ResumeAsync(id, cancellationToken: Token);
        var prior = await gateway.PrepareRewindAsync(id, cancellationToken: Token);
        Assert.NotNull(prior);
        await api.SendAsync(HttpMethod.Post, "/v1/runs", new { session_id = id, input = "hold" }, HttpStatusCode.Accepted);
        await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        try
        {
            var next = await api.SendAsync(HttpMethod.Post, "/v1/runs",
                new { session_id = id, input = "queued", if_busy = "queue" }, HttpStatusCode.Accepted);
            Assert.Equal("queued", next.GetProperty("delivery").GetString());
            var error = await Record.ExceptionAsync(() => gateway.RewindAsync(prior, Token));
            Assert.True(error is GatewayRpcException or InvalidOperationException, error?.ToString());
            Assert.Equal(["retained", "hold"], api.Host.Store.Messages(id).Where(m => m.Role == "user").Select(m => m.Content));
        }
        finally { api.Provider.Release.TrySetResult(); }
        var timeout = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < timeout && api.Provider.Calls.Count != 3) await Task.Delay(20, Token);
        Assert.Equal(3, api.Provider.Calls.Count);
        Assert.Equal(["retained", "hold", "queued"], api.Provider.Calls.Last().Where(m => m.Role == "user").Select(m => m.Content));
    }
}
