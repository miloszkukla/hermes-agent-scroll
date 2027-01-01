using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class SideJobTests
{
    private SideJobLease? Supervised(SessionStore owner, string? id = null, bool api = false)
    {
        var (session, route) = owner.ReadSideDestination(id ?? _id, api, api ? Workspace : null);
        return owner.TryStartSideExecution(session, route, SideJobKind.Background, Model, null, null,
            api ? Workspace : null, api ? Nonce() : null);
    }

    [Fact]
    public void OnlyTheExactActivePrivateSessionCanRequestOneStop()
    {
        using var peer = new SessionStore(Database);
        using var other = new SessionStore(Database, "different");
        using var lease = Start();
        var wrong = _store.Create("wrong").Id;
        Assert.False(other.RequestSideJobStop(_id, lease.Id));
        Assert.False(peer.RequestSideJobStop(wrong, lease.Id));
        Assert.False(peer.RequestSideJobStop(_id, lease.Id[..8]));
        Assert.False(peer.RequestSideJobStop(_id, lease.Id + " "));
        Assert.False(peer.RequestSideJobStop(_id, Nonce()));
        Assert.True(_store.IsSideJobActive(lease));
        Assert.True(peer.RequestSideJobStop(_id, lease.Id));
        Assert.False(peer.RequestSideJobStop(_id, lease.Id));
        Assert.False(_store.RequestSideJobStop(_id, lease.Id));
        Assert.False(_store.RequestSideJobStop(lease));
        Assert.False(_store.IsSideJobActive(lease));
        Assert.Equal(SideJobStatus.Stopping, peer.SideJob(_id, lease.Id)!.Status);
        Assert.Null(peer.SideJob(_id, lease.Id)!.FinishedAt);
        Assert.False(peer.FinishSideJob(lease, SideJobStatus.Completed, "foreign-finding-marker"));
        Assert.True(_store.FinishSideJob(lease, SideJobStatus.Completed, "late finding"));
        var result = peer.SideJob(_id, lease.Id)!;
        Assert.Equal(SideJobStatus.Cancelled, result.Status);
        Assert.Null(result.Summary);
        Assert.False(peer.RequestSideJobStop(_id, lease.Id));
        AssertAbsent("late finding", "foreign-finding-marker");
    }

    [Fact]
    public void ArchivedDeletedAndAbandonedTasksAreNotStoppable()
    {
        using var peer = new SessionStore(Database);
        var dead = Start();
        dead.Dispose();
        Assert.False(peer.RequestSideJobStop(_id, dead.Id));
        Assert.Equal(SideJobStatus.Interrupted, peer.SideJob(_id, dead.Id)!.Status);
        using var task = Start();
        _store.Archive(_id, true);
        Assert.False(peer.RequestSideJobStop(_id, task.Id));
        _store.Archive(_id, false);
        Assert.False(peer.RequestSideJobStop(_id, task.Id));
        _store.Delete(_id);
        Assert.False(peer.RequestSideJobStop(_id, task.Id));
    }

    [Fact]
    public async Task CompetingStopsAndCompletionLinearizeAtTheSameDurableTransition()
    {
        using var one = new SessionStore(Database);
        using var two = new SessionStore(Database);
        using var task = Start();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Stop(SessionStore owner)
        {
            await gate.Task.WaitAsync(Token);
            return owner.RequestSideJobStop(_id, task.Id);
        }
        var a = Stop(one);
        var b = Stop(two);
        var finish = Task.Run(async () =>
        {
            await gate.Task.WaitAsync(Token);
            return _store.FinishSideJob(task, SideJobStatus.Completed, "only if completed");
        }, Token);
        gate.SetResult();
        var results = await Task.WhenAll(a, b);
        Assert.True(await finish);
        Assert.InRange(results.Count(value => value), 0, 1);
        var final = one.SideJob(_id, task.Id)!;
        bool stopped = results.Any(value => value);
        Assert.Equal(stopped ? SideJobStatus.Cancelled : SideJobStatus.Completed, final.Status);
        Assert.Equal(stopped ? null : "only if completed", final.Summary);
        Assert.False(two.RequestSideJobStop(_id, task.Id));
    }

    [Fact]
    public void SupervisedAdmissionAndExecutionTicketsCommitTogether()
    {
        using var peer = new SessionStore(Database);
        Execute("CREATE TRIGGER reject_ticket BEFORE INSERT ON side_executions BEGIN SELECT RAISE(ABORT,'slot'); END");
        Assert.Throws<SqliteException>(() => Supervised(_store));
        Assert.Empty(peer.SideJobs(_id));
        Execute("DROP TRIGGER reject_ticket");
        using var live = Supervised(_store);
        Assert.NotNull(live);
        using var other = Supervised(peer);
        Assert.NotNull(other);
        Assert.Null(Supervised(_store));
        Assert.Equal(2L, Execute("SELECT count(*) FROM side_executions"));
        Assert.True(_store.FinishSideJob(live, SideJobStatus.Completed, "done"));
        Assert.Equal(1L, Execute("SELECT count(*) FROM side_executions"));
        Assert.True(peer.FinishSideJob(other, SideJobStatus.Failed));
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_executions"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TerminalDeliveryAndStoreShutdownRetainOnlyTheProviderSlotUntilExit(bool api)
    {
        var id = api ? _store.Create(workspace: Workspace, apiManaged: true).Id : _id;
        using var peer = new SessionStore(Database);
        using var owner = new SessionStore(Database);
        using var running = Supervised(owner, id, api);
        Assert.NotNull(running);
        using var sibling = api ? null : Supervised(peer);
        if (!api) Assert.NotNull(sibling);
        Assert.Equal(!api, peer.RequestSideJobStop(id, running.Id));
        Assert.True(owner.FinishSideJob(running, SideJobStatus.Cancelled, retainExecution: true));
        Assert.False(owner.TryAddSideJobUsage(running, new TokenUsage(500, 300)));
        owner.Dispose();
        if (api) Assert.Empty(peer.SideJobs(id));
        else Assert.Equal(SideJobStatus.Cancelled, peer.SideJob(id, running.Id)!.Status);
        Assert.Null(Supervised(peer, id, api));
        running.Dispose();
        using var replacement = Supervised(peer, id, api);
        Assert.NotNull(replacement);
        Assert.NotEqual(running.Id, replacement.Id);
        Assert.True(peer.FinishSideJob(replacement, SideJobStatus.Completed));
        if (sibling != null) Assert.True(peer.FinishSideJob(sibling, SideJobStatus.Failed));
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_executions"));
        Assert.Equal(0, peer.Usage().Requests);
    }

    [Fact]
    public void FailedSettlementAndLostStoreDoNotFreeALiveProviderAfterReceiptRecovery()
    {
        using var owner = new SessionStore(Database);
        using var live = Supervised(owner);
        using var sibling = Supervised(_store);
        Assert.NotNull(live);
        Assert.NotNull(sibling);
        Execute("""
            CREATE TRIGGER reject_result BEFORE UPDATE OF finished ON side_jobs
            WHEN new.finished IS NOT NULL BEGIN SELECT RAISE(ABORT,'write failure'); END
            """);
        Assert.Throws<SqliteException>(() => owner.FinishSideJob(live, SideJobStatus.Cancelled, retainExecution: true));
        Execute("DROP TRIGGER reject_result");
        owner.Dispose();
        Assert.Equal(SideJobStatus.Interrupted, _store.SideJob(_id, live.Id)!.Status);
        Assert.Equal(SideJobStatus.Running, _store.SideJob(_id, sibling.Id)!.Status);
        Assert.Null(Supervised(_store));
        live.Dispose();
        using var replacement = Supervised(_store);
        Assert.NotNull(replacement);
        Assert.True(_store.FinishSideJob(replacement, SideJobStatus.Completed));
        Assert.True(_store.FinishSideJob(sibling, SideJobStatus.Completed));
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_executions"));
    }

    [Fact]
    public void RevokingApiReceiptsCannotIncreaseExecutionCapacityOrAllowAPrivateStop()
    {
        var id = _store.Create(workspace: Workspace, apiManaged: true).Id;
        using var peer = new SessionStore(Database);
        using var api = Supervised(_store, id, true);
        Assert.NotNull(api);
        Assert.False(peer.RequestSideJobStop(id, api.Id));
        _store.SetWorkspace(id, null);
        _store.SetWorkspace(id, Workspace);
        Assert.False(_store.IsSideJobActive(api));
        Assert.False(_store.FinishSideJob(api, SideJobStatus.Failed));
        Assert.Null(Supervised(peer, id, true));
        Assert.Empty(peer.SideJobs(id));
        api.Dispose();
        using var next = Supervised(peer, id, true);
        Assert.NotNull(next);
        _store.Delete(id);
        Assert.Equal(0L, Execute("SELECT count(*) FROM side_executions"));
    }
}
