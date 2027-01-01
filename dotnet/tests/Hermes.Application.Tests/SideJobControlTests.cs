using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(SideJobKind.Background)]
    [InlineData(SideJobKind.Review)]
    public async Task SideJobOnlyOnePrivateClientStopsTheExactJobAndTheOwnerCancelsItsProvider(SideJobKind kind)
    {
        var provider = new DelayedSideProvider();
        using var owner = new AgentHost(_profile, _ => provider);
        using var peer = new AgentHost(_profile, _ => throw new InvalidOperationException("No peer inference"));
        using var foreign = new AgentHost(new Profile(_profile.Root, "elsewhere"), _ => provider);
        string id = owner.CreateChat().Id;
        string other = owner.CreateChat().Id;
        owner.Store.Append(id, new ChatMessage("user", "visible context"));
        var job = await owner.StartSideJobAsync(id, kind, "explain", Allow, Token);
        Assert.NotNull(job);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(foreign.TryStopSideJob(id, job.Id));
            Assert.False(peer.TryStopSideJob(other, job.Id));
            Assert.False(_host.TryStopSideJob(id, job.Id[..8]));
            Assert.False(_host.TryStopSideJob(id, Guid.NewGuid().ToString("N")));
            Assert.False(provider.SawCancellation.IsCancellationRequested);
            var gate = Signal();
            async Task<bool> Stop(AgentHost host)
            {
                await gate.Task.WaitAsync(Token);
                return host.TryStopSideJob(id, job.Id);
            }
            var first = Stop(_host);
            var second = Stop(peer);
            gate.SetResult();
            Assert.Single(await Task.WhenAll(first, second), stopped => stopped);
            Assert.False(owner.TryStopSideJob(id, job.Id));
            Assert.False(peer.TryStopSideJob(id, job.Id));
            var receipt = await job.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(SideJobStatus.Cancelled, receipt.Status);
            Assert.Null(receipt.Summary);
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.False(provider.Ended.Task.IsCompleted);
            Assert.Equal(receipt, peer.Store.SideJob(id, job.Id));
            provider.Release.SetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(receipt, peer.Store.SideJob(id, job.Id));
            Assert.Equal("visible context", Assert.Single(peer.Store.Messages(id)).Content);
            Assert.Equal(1, provider.Calls);
            Assert.Equal(1, peer.Store.Usage().Requests);
            Assert.Empty(_routes);
        }
        finally { provider.Release.TrySetResult(); }
    }

    [Fact]
    public async Task SideJobTwoCancelledProvidersRetainBothSlotsAcrossHostShutdown()
    {
        var a = new DelayedSideProvider();
        var b = new DelayedSideProvider();
        using var first = new AgentHost(_profile, _ => a);
        using var second = new AgentHost(_profile, _ => b);
        var id = _host.CreateChat().Id;
        Task<SideJobHandle?> Start(AgentHost host) => host.StartSideJobAsync(id, SideJobKind.Background, "private", Allow, Token);
        var one = await Start(first);
        var two = await Start(second);
        Assert.NotNull(one);
        Assert.NotNull(two);
        try
        {
            await Task.WhenAll(a.Entered.Task, b.Entered.Task).WaitAsync(TimeSpan.FromSeconds(10), Token);
            await Assert.ThrowsAsync<SideJobBusyException>(() => Start(_host));
            Assert.True(_host.TryStopSideJob(id, one.Id));
            Assert.Equal(SideJobStatus.Cancelled, (await one.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token)).Status);
            first.Dispose();
            second.Dispose();
            Assert.Equal(SideJobStatus.Cancelled, (await two.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token)).Status);
            Assert.False(a.Ended.Task.IsCompleted || b.Ended.Task.IsCompleted);
            Assert.All(_host.Store.SideJobs(id), receipt => Assert.Equal(SideJobStatus.Cancelled, receipt.Status));
            await Assert.ThrowsAsync<SideJobBusyException>(() => Start(_host));
            Assert.Empty(_routes);
            a.Release.SetResult();
            await a.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            var replacement = await UntilSideExecutionExits(() => Start(_host));
            Assert.NotNull(replacement);
            Assert.Equal(SideJobStatus.Completed, (await replacement.Completion.WaitAsync(Token)).Status);
            Assert.Single(_routes);
            Assert.Equal(3, _host.Store.Usage().Requests);
            Assert.Equal(1, b.Calls);
            Assert.False(b.Ended.Task.IsCompleted);
            Assert.DoesNotContain(_host.Store.SideJobs(id), receipt => receipt.Summary == "Late answer");
        }
        finally
        {
            a.Release.TrySetResult();
            b.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task SideJobSimultaneousApprovalsAcrossThreeClientsAdmitOnlyTwoProviders()
    {
        var provider = new DelayedSideProvider();
        using var a = new AgentHost(_profile, _ => provider);
        using var b = new AgentHost(_profile, _ => provider);
        using var c = new AgentHost(_profile, _ => provider);
        string id = _host.CreateChat().Id;
        var allow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SideJobHandle?> Start(AgentHost host)
        {
            try { return await host.StartSideJobAsync(id, SideJobKind.Background, "private", (_, _) => allow.Task, Token); }
            catch (SideJobBusyException) { return null; }
        }
        try
        {
            var pending = new[] { Start(a), Start(b), Start(c) };
            Assert.Empty(_host.Store.SideJobs(id));
            allow.SetResult(true);
            var active = (await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10), Token)).OfType<SideJobHandle>().ToArray();
            Assert.Equal(2, active.Length);
            Assert.Equal(2, _host.Store.SideJobs(id).Count);
            provider.Release.SetResult();
            var results = await Task.WhenAll(active.Select(j => j.Completion)).WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.All(results, result => Assert.Equal(SideJobStatus.Completed, result.Status));
            Assert.Equal(2, provider.Calls);
            Assert.Equal(2, _host.Store.Usage().Requests);
        }
        finally
        {
            allow.TrySetResult(false);
            provider.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task SideJobApiCancellationRetainsCapacityAcrossHostsAndPrivateControlsCannotReachIt()
    {
        var provider = new DelayedSideProvider();
        using var owner = new AgentHost(_profile, _ => provider);
        string id = _host.Store.Create(workspace: _workspace, apiManaged: true).Id;
        string nonce = Guid.NewGuid().ToString("N");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = owner.RunApiBackgroundAsync(id, _workspace, "work", false, nonce, caller.Token);
        Task<string> Start() => _host.RunApiBackgroundAsync(id, _workspace, "next", false, Guid.NewGuid().ToString("N"), Token);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(_host.TryStopSideJob(id, nonce));
            Assert.Empty(_host.Store.SideJobs(id));
            Assert.False(provider.SawCancellation.IsCancellationRequested);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5), Token));
            owner.Dispose();
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.False(provider.Ended.Task.IsCompleted);
            await Assert.ThrowsAsync<SideJobBusyException>(Start);
            Assert.Empty(_routes);
            provider.Release.SetResult();
            await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal("Done", await UntilSideExecutionExits(Start));
            Assert.Empty(_host.Store.SideJobs(id));
            Assert.Empty(_host.Store.Messages(id));
            Assert.Equal(2, _host.Store.Usage().Requests);
        }
        finally { provider.Release.TrySetResult(); }
    }

    // A provider can publish its own "ended" signal immediately before returning to the
    // supervisor. Wait only for that cleanup handoff, with no second admitted request.
    private static async Task<T> UntilSideExecutionExits<T>(Func<Task<T>> start)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            try { return await start().WaitAsync(timeout.Token); }
            catch (SideJobBusyException) { await Task.Delay(20, timeout.Token); }
        }
    }
}
