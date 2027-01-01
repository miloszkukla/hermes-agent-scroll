using Hermes.SessionServer;
using static System.Net.HttpStatusCode;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed partial class PauseTests
{
    [Fact]
    public async Task ManualAndTimedJobsWaitBeforeClaimingAnOccurrence()
    {
        await using var api = new ApiFixture();
        api.Host.Pause.Engage(LocalReason);
        await api.StartAsync();
        var created = await api.SendAsync(HttpMethod.Post, "/api/jobs", new
        {
            name = "Check", prompt = "weather", schedule = "every 2h"
        });
        string path = "/api/jobs/" + created.GetProperty("job").GetProperty("id").GetString();
        AssertPaused(await api.SendAsync(HttpMethod.Post, path + "/run", expected: ServiceUnavailable));
        await api.SendAsync(HttpMethod.Post, path + "/pause");
        await api.SendAsync(HttpMethod.Post, path + "/resume");
        var history = await api.SendAsync(HttpMethod.Get, path + "/history");
        Assert.Empty(history.GetProperty("runs").EnumerateArray());
        Assert.Empty(api.Provider.Calls);
        await api.StopAsync();

        using var registry = new ApiSessionRegistry(api.Host);
        await using var service = new TurnService(api.Host, registry, Token);
        var scheduler = new ApiJobs(api.Host, service).Scheduler;
        var due = scheduler.Create(new("Due", "local", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")));
        Assert.Equal(0, await scheduler.TickAsync(Token));
        Assert.Empty(scheduler.History(due.Id));
        Assert.Equal(due.NextRunAt, scheduler.Get(due.Id)!.NextRunAt);
        Assert.Empty(api.Provider.Calls);
        Assert.True(api.Host.Pause.Resume());
        Assert.Equal(1, await scheduler.TickAsync(Token));
        Assert.Equal("hello local", Assert.Single(scheduler.History(due.Id)).Output);
        Assert.Single(api.Provider.Calls);
        Assert.Equal(0, await scheduler.TickAsync(Token));
    }

    [Fact]
    public async Task ManualJobClaimedBeforePauseMayFinishAndHistoryStaysReadable()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var job = await api.SendAsync(HttpMethod.Post, "/api/jobs", new
        {
            name = "Before", prompt = "hold", schedule = "in 2h"
        });
        string path = "/api/jobs/" + job.GetProperty("job").GetProperty("id").GetString();
        var executing = api.SendAsync(HttpMethod.Post, path + "/run");
        await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        api.Host.Pause.Engage(LocalReason);
        api.Provider.Release.TrySetResult();
        var answer = await executing;
        Assert.Equal("hello hold", answer.GetProperty("run").GetProperty("output").GetString());
        AssertPaused(await api.SendAsync(HttpMethod.Post, path + "/run", expected: ServiceUnavailable));
        var history = await api.SendAsync(HttpMethod.Get, path + "/history");
        Assert.Single(history.GetProperty("runs").EnumerateArray());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task APreexistingJobClaimSurvivesAWaitForServerCapacity()
    {
        await using var api = new ApiFixture();
        using var registry = new ApiSessionRegistry(api.Host);
        await using var service = new TurnService(api.Host, registry, Token);
        var scheduler = new ApiJobs(api.Host, service).Scheduler;
        var job = scheduler.Create(new("Claimed", "already admitted", "in 2h"));
        var held = new TurnInput(TurnKind.Run, null, null, null, null, [], new("user", "hold"), false, true, null);
        for (int i = 0; i < TurnService.MaximumActive; i++) service.Start(held, Token);
        Assert.Equal(TurnService.MaximumActive, service.Active);
        var waiting = scheduler.RunNowAsync(job.Id, Token);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        while (!scheduler.Get(job.Id)!.Running) await Task.Delay(20, budget.Token);
        Assert.False(waiting.IsCompleted);
        api.Host.Pause.Engage(LocalReason);
        api.Provider.Release.TrySetResult();
        Assert.Equal("hello already admitted", (await waiting.WaitAsync(budget.Token)).Output);
        Assert.Equal(TurnService.MaximumActive + 1, api.Provider.Calls.Count);
        Assert.Single(scheduler.History(job.Id));
    }

    [Fact]
    public async Task SignedWebhookDeduplicationPrecedesPauseAndDeniedDeliveriesRemainUnclaimed()
    {
        await using var hook = new WebhookFixture();
        await hook.StartAsync(signature: "github");
        await hook.SendAsync(Accepted, id: "original");
        await hook.IdleAsync();
        hook.Api.Host.Pause.Engage(LocalReason);
        // GitHub signs the body. A changed, unsigned delivery ID still replays the original receipt.
        var duplicate = await hook.SendAsync(OK, id: "changed-unsigned-id");
        Assert.Equal("duplicate", duplicate.GetProperty("status").GetString());
        const string next = """{"type":"push","message":"new delivery"}""";
        AssertPaused(await hook.SendAsync(ServiceUnavailable, next, id: "new"));
        await hook.SendAsync(NotFound, next, scheme: "none", id: "new");
        Assert.Single(hook.Api.Provider.Calls);
        Assert.True(hook.Api.Host.Pause.Resume());
        await hook.SendAsync(Accepted, next, id: "new");
        await hook.IdleAsync();
        Assert.Equal(2, hook.Api.Provider.Calls.Count);
    }
}
