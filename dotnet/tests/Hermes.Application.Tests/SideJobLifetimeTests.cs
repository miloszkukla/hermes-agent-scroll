using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task SideJobCapacityIncludesPendingApprovalsAndCallerCancellationAppliesOnlyToAdmission()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => _host.CreateChat().Id).ToArray();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SideJobHandle?> Start(string id) =>
            _host.StartSideJobAsync(id, SideJobKind.Background, "private task", (_, _) => decision.Task, waiting.Token);
        var first = Start(ids[0]);
        var second = Start(ids[0]);
        await Assert.ThrowsAsync<SideJobBusyException>(() => Start(ids[0]));
        var third = Start(ids[1]);
        var fourth = Start(ids[1]);
        await Assert.ThrowsAsync<SideJobBusyException>(() => Start(ids[2]));
        Assert.Empty(_routes);
        await waiting.CancelAsync();
        foreach (var task in new[] { first, second, third, fourth })
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        decision.TrySetResult(true);
        Assert.Empty(_provider.Requests);
        Assert.All(ids, id => Assert.Empty(_host.Store.SideJobs(id)));

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = Signal();
        var release = Signal();
        _provider.Respond = async (_, ct) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return new("assistant", "Still active");
        };
        var job = await _host.StartSideJobAsync(ids[0], SideJobKind.Background, "Go", Allow, caller.Token);
        Assert.NotNull(job);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            await caller.CancelAsync();
        }
        finally { release.TrySetResult(); }
        Assert.Equal(SideJobStatus.Completed, (await job.Completion.WaitAsync(Token)).Status);
    }

    [Fact]
    public async Task SideJobNonCooperativeProviderRetainsCapacityWithoutReplayOrDoubleCharges()
    {
        var provider = new DelayedSideProvider();
        using var host = new AgentHost(_profile, _ => provider);
        var id = host.CreateChat().Id;
        Task<SideJobHandle?> Start() => host.StartSideJobAsync(id, SideJobKind.Background, "Test", Allow, Token);
        var first = await Start();
        Assert.NotNull(first);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(host.TryStopSideJob(id, first.Id));
            var receipt = await first.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(SideJobStatus.Cancelled, receipt.Status);
            Assert.Null(receipt.Summary);
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.False(provider.Ended.Task.IsCompleted);
            Assert.Equal(new TokenUsage(10, 4, 3), receipt.Usage);
            var second = await Start();
            Assert.NotNull(second);
            await Assert.ThrowsAsync<SideJobBusyException>(() => Start());
            provider.Release.SetResult();
            var completed = await second.Completion.WaitAsync(Token);
            Assert.Equal(SideJobStatus.Completed, completed.Status);
            Assert.Equal(new TokenUsage(10, 4, 3), completed.Usage);
            Assert.Equal(2, host.Store.Usage().Requests);
            Assert.Equal(2, provider.Calls);
            Assert.Equal(receipt, host.Store.SideJob(id, first.Id));
            Assert.Empty(host.Store.Messages(id));
        }
        finally { provider.Release.TrySetResult(); }
    }

    [Fact]
    public async Task SideJobShutdownSettlesBeforeStoreClosesAndRestartOnlyReadsReceipts()
    {
        var profile = new Profile(_profile.Root, "side-shutdown");
        var provider = new DelayedSideProvider();
        var host = new AgentHost(profile, _ => provider);
        host.Configure(new() { Model = "pinned" });
        var id = host.CreateChat().Id;
        var job = await host.StartSideJobAsync(id, SideJobKind.Background, "continue", Allow, Token);
        Assert.NotNull(job);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var approval = host.StartSideJobAsync(id, SideJobKind.Background, "pending", (_, _) => decision.Task, Token);
            host.Dispose();
            var receipt = await job.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(SideJobStatus.Cancelled, receipt.Status);
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.Null(receipt.Summary);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => approval.WaitAsync(TimeSpan.FromSeconds(5), Token));
            decision.TrySetResult(true);
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                host.StartSideJobAsync(id, SideJobKind.Background, "later", Allow, Token));
            using var reopened = new AgentHost(profile, _ => provider);
            Assert.Equal(receipt, Assert.Single(reopened.Store.SideJobs(id)));
            Assert.False(reopened.TryStopSideJob(id, job.Id));
            Assert.Equal(1, provider.Calls);
            provider.Release.SetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(receipt, reopened.Store.SideJob(id, job.Id));
        }
        finally
        {
            provider.Release.TrySetResult();
            host.Dispose();
        }
    }

    [Fact]
    public async Task SideJobDeadlineReleasesTheCallerButNeverPersistsLateText()
    {
        var provider = new DelayedSideProvider();
        using var host = new AgentHost(_profile, _ => provider) { SideJobTimeout = TimeSpan.FromSeconds(1) };
        var id = host.CreateChat().Id;
        var job = await host.StartSideJobAsync(id, SideJobKind.Background, "late", Allow, Token);
        Assert.NotNull(job);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var result = await job.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(SideJobStatus.Incomplete, result.Status);
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.False(provider.Ended.Task.IsCompleted);
            Assert.Null(result.Summary);
            provider.Release.SetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(result, host.Store.SideJob(id, job.Id));
        }
        finally { provider.Release.TrySetResult(); }
    }
}
