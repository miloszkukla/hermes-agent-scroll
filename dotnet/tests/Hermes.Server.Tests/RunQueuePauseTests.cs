using static System.Net.HttpStatusCode;
using static Hermes.Server.Tests.ApiFixture;
using static Hermes.Server.Tests.PauseTests;

namespace Hermes.Server.Tests;

public sealed partial class RunQueueTests
{
    [Fact]
    public async Task PausedHeadMayFinishButCannotPromoteFollowersOrAcceptInterrupts()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string session = Session(head);
        var follower = await Submit(api, session, "queued before pause", "queue", "waiting");
        var withdrawn = await Submit(api, session, "withdraw", "queue");
        api.Host.Pause.Engage(LocalReason);
        foreach (var delivery in new[] { "interrupt", "queue", "steer" })
            AssertPaused(await Submit(api, session, "new work", delivery, delivery, ServiceUnavailable));
        Assert.False(api.Provider.Cancelled.Task.IsCompleted);
        Assert.Equal("queued", Field(await Submit(api, session, "queued before pause", "queue", "waiting"), "status"));
        Assert.Equal("withdrawn", Field(await api.SendAsync(HttpMethod.Post, PathOf(withdrawn) + "/cancel"), "reason"));
        api.Provider.Release.TrySetResult();
        var events = await Events(api, follower);
        Assert.DoesNotContain(events, row => Field(row, "event") == "run.started");
        var settled = await api.SendAsync(HttpMethod.Get, PathOf(follower));
        Assert.Equal("failed", Field(settled, "status"));
        Assert.Equal("not_dispatched", Field(settled, "reason"));
        Assert.DoesNotContain(LocalReason, settled.GetRawText());
        Assert.Equal("completed", Field(await api.SendAsync(HttpMethod.Get, PathOf(head)), "status"));
        Assert.Single(api.Provider.Calls);
        Assert.DoesNotContain(api.Host.Store.Messages(session), row => row.Content == "queued before pause");

        Assert.True(api.Host.Pause.Resume());
        await api.StopAsync();
        await api.StartAsync();
        var receipt = await Submit(api, session, "queued before pause", "queue", "waiting");
        Assert.True(receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal(PathOf(follower), PathOf(receipt));
        Assert.Equal("failed", Field(receipt, "status"));
        Assert.Single(api.Provider.Calls);
        var explicitRetry = await Submit(api, session, "queued before pause", "queue", "new-key");
        Assert.Equal("run.completed", Field((await Events(api, explicitRetry))[^1], "event"));
        Assert.Equal(2, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task PausePreservesExistingGuidanceReceiptsAndAllowsStopping()
    {
        await using var api = new ApiFixture();
        var head = await Hold(api);
        string steer = PathOf(head) + "/steer";
        var guidance = new { input = "approved correction" };
        var accepted = await api.SendAsync(HttpMethod.Post, steer, guidance, retry: "original");
        api.Host.Pause.Engage(LocalReason);
        var replay = await api.SendAsync(HttpMethod.Post, steer, guidance, retry: "original");
        Assert.Equal(accepted.GetRawText(), replay.GetRawText());
        await api.SendAsync(HttpMethod.Post, steer, new { input = "changed" }, Conflict, "original");
        AssertPaused(await api.SendAsync(HttpMethod.Post, steer, new { input = "new" }, ServiceUnavailable));
        await api.SendAsync(HttpMethod.Post, PathOf(head) + "/stop");
        await api.Provider.Cancelled.Task.WaitAsync(Budget, Token);
        await Events(api, head);
        Assert.Single(api.Provider.Calls);
        Assert.Equal("cancelled", Field(await api.SendAsync(HttpMethod.Get, PathOf(head)), "status"));
    }
}
