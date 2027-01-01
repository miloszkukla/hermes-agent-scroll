using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class WorkerOutcomeTests
{
    [Fact]
    public void ApiReadsAndWritesRequireAnExactAuthorizedParentProfileWorkspaceAndWorker()
    {
        using var store = new SessionStore(Database);
        using var other = new SessionStore(Database, "other");
        var api = Chat(store, true);
        var sibling = Chat(store, true);
        var local = Chat(store);
        var privateWorker = Assert.Single(store.StartWorkers(local, 1));
        var item = Assert.Single(store.StartApiWorkers(api, Workspace, 1));
        Assert.Empty(store.ApiWorkers(local, Workspace));
        Assert.Null(store.ApiWorker(local, Workspace, privateWorker.Id));
        Assert.Null(store.ApiWorker(sibling, Workspace, item.Id));
        Assert.Null(store.ApiWorker(api, Workspace, null!));
        Assert.Null(store.ApiWorker(api, Workspace, item.Id[..8]));
        Assert.Null(other.ApiWorker(api, Workspace, item.Id));
        Assert.Empty(other.ApiWorkers(api, Workspace));
        Assert.Empty(store.Workers(api));
        Assert.Null(store.Worker(api, item.Id));
        Assert.False(store.FinishWorker(api, item.Id, WorkerStatus.Completed, "not private"));
        Assert.False(store.FinishApiWorker(local, Workspace, privateWorker.Id, WorkerStatus.Completed, "not shared"));
        Assert.False(store.FinishApiWorker(sibling, Workspace, item.Id, WorkerStatus.Completed, "wrong chat"));
        Assert.False(other.FinishApiWorker(api, Workspace, item.Id, WorkerStatus.Completed, "wrong profile"));
        Assert.Throws<KeyNotFoundException>(() => other.StartApiWorkers(api, Workspace, 1));
        Assert.Throws<KeyNotFoundException>(() => store.StartApiWorkers(local, Workspace, 1));
        Assert.Throws<KeyNotFoundException>(() => store.StartWorkers(api, 1));
        foreach (var wrong in new[] { null, "", Workspace + "/", Workspace.ToUpperInvariant() })
        {
            Assert.Empty(store.ApiWorkers(api, wrong));
            Assert.Null(store.ApiWorker(api, wrong, item.Id));
            Assert.Throws<KeyNotFoundException>(() => store.StartApiWorkers(api, wrong, 1));
            Assert.False(store.FinishApiWorker(api, wrong, item.Id, WorkerStatus.Completed, "wrong workspace"));
            Assert.Equal(0, store.InterruptApiWorkers(api, wrong));
        }
        Assert.Equal(item, store.ApiWorker(api, Workspace, item.Id));
        Assert.True(store.FinishApiWorker(api, Workspace, item.Id, WorkerStatus.Completed, "authorized outcome"));
        store.Archive(api, true);
        Assert.Throws<KeyNotFoundException>(() => store.StartApiWorkers(api, Workspace, 1));
        Assert.Equal("authorized outcome", Assert.Single(store.ApiWorkers(api, Workspace)).Summary);
        store.SetWorkspace(api, null);
        Assert.Null(store.ApiWorker(api, null, item.Id));
        store.SetWorkspace(api, Workspace);
        Assert.Null(store.ApiWorker(api, Workspace, item.Id));
        Assert.Equal(privateWorker, Assert.Single(store.Workers(local)));
    }

    [Fact]
    public void ADetachedApiParentDoesNotMatchAnEmptyOrNamedWorkspace()
    {
        using var store = new SessionStore(Database);
        var id = store.Create(apiManaged: true).Id;
        store.Append(id, new("user", "message"));
        WorkerOutcome worker;
        using (var owner = new SessionStore(Database))
        {
            worker = Assert.Single(owner.StartApiWorkers(id, null, 1));
            Assert.Equal(worker, store.ApiWorker(id, null, worker.Id));
            Assert.Equal(0, store.InterruptApiWorkers(id, null));
        }
        Assert.Empty(store.ApiWorkers(id, ""));
        Assert.Equal(0, store.InterruptApiWorkers(id, Workspace));
        Assert.Equal(0, store.InterruptWorkers(id));
        Assert.Equal(WorkerStatus.Interrupted, store.ApiWorker(id, null, worker.Id)!.Status);
        Assert.Equal(1, store.InterruptApiWorkers(id, null));
        Assert.Equal(0, store.InterruptApiWorkers(id, null));
        Assert.NotNull(store.ApiWorker(id, null, worker.Id)!.FinishedAt);
    }

    [Fact]
    public void RewindRevokesOnlyCutWorkersAndRefusesLateCompletionEvenAfterAnIdenticalNewPrompt()
    {
        using var store = new SessionStore(Database);
        var id = Chat(store, true);
        var first = Assert.Single(store.StartApiWorkers(id, Workspace, 1));
        Assert.True(store.FinishApiWorker(id, Workspace, first.Id, WorkerStatus.Completed, "earlier"));
        var firstReply = store.Append(id, new("assistant", "reply"));
        var target = store.Append(id, new("user", "cut"));
        var batch = store.StartApiWorkers(id, Workspace, 2);
        Assert.True(store.FinishApiWorker(id, Workspace, batch[0].Id, WorkerStatus.Completed, "secret-worker-result"));
        store.Append(id, new("assistant", "answer"));
        store.Append(id, new("user", "later"));
        var later = Assert.Single(store.StartApiWorkers(id, Workspace, 1));
        store.Compact(id, firstReply.Sequence, new("user", "handoff"));
        var child = store.Branch(id, apiManaged: true);
        Assert.Empty(store.ApiWorkers(child.Id, Workspace));

        var operation = Guid.NewGuid().ToString("N");
        using var peer = new SessionStore(Database);
        var receipt = peer.ApiRewind(id, Workspace, target.Sequence, operation);
        Assert.Equal(firstReply.Sequence, receipt.NewHeadId);
        Assert.Equal("earlier", Assert.Single(store.ApiWorkers(id, Workspace)).Summary);
        Assert.Null(store.ApiWorker(id, Workspace, batch[0].Id));
        Assert.Null(store.ApiWorker(id, Workspace, batch[1].Id));
        Assert.Null(store.ApiWorker(id, Workspace, later.Id));
        Assert.Equal(1L, Execute("SELECT count(*) FROM worker_outcomes"));
        Assert.Equal(0L, Execute("SELECT count(*) FROM api_rewind_messages WHERE content='secret-worker-result'"));
        Assert.DoesNotContain("secret-worker-result", store.ExportJson(id));
        var replacement = store.Append(id, new("user", "cut"));
        Assert.True(replacement.Sequence > target.Sequence);
        Assert.False(store.FinishApiWorker(id, Workspace, batch[1].Id, WorkerStatus.Completed, "late"));
        Assert.False(store.FinishApiWorker(id, Workspace, later.Id, WorkerStatus.Completed, "late"));
        var fresh = Assert.Single(store.StartApiWorkers(id, Workspace, 1));
        Assert.Equal(receipt, peer.ApiRewind(id, Workspace, target.Sequence, operation));
        Assert.Equal(fresh, store.ApiWorker(id, Workspace, fresh.Id));
    }

    [Fact]
    public void AFailedRewindKeepsTheEntireOutcomeAndItsLivePrompt()
    {
        using var store = new SessionStore(Database);
        var id = Chat(store, true);
        var anchor = store.LatestUserMessage(id)!;
        var item = Assert.Single(store.StartApiWorkers(id, Workspace, 1));
        var operation = Guid.NewGuid().ToString("N");
        Execute("""
            CREATE TRIGGER reject_report_delete BEFORE DELETE ON worker_outcomes
            BEGIN SELECT RAISE(ABORT,'synthetic'); END
            """);
        Assert.Throws<SqliteException>(() => store.ApiRewind(id, Workspace, anchor.Sequence, operation));
        Assert.Equal(item, store.ApiWorker(id, Workspace, item.Id));
        Assert.Equal(anchor, store.LatestUserMessage(id));
        Assert.Null(store.ApiRewindResult(id, Workspace, operation));
        Assert.True(store.FinishApiWorker(id, Workspace, item.Id, WorkerStatus.Completed, "still valid"));
    }

    [Fact]
    public void ARewindDuringRedactionCannotRestoreADeletedResult()
    {
        using var store = new SessionStore(Database);
        using var peer = new SessionStore(Database);
        var id = Chat(store, true);
        var anchor = store.LatestUserMessage(id)!;
        var item = Assert.Single(store.StartApiWorkers(id, Workspace, 1));

        IEnumerable<string> DuringRedaction()
        {
            peer.ApiRewind(id, Workspace, anchor.Sequence, Guid.NewGuid().ToString("N"));
            yield return "placeholder";
        }

        Assert.False(store.FinishApiWorker(id, Workspace, item.Id, WorkerStatus.Completed,
            "late-worker-result", DuringRedaction()));
        Assert.Empty(store.ApiWorkers(id, Workspace));
        Assert.Empty(store.Messages(id));
        AssertAbsent("late-worker-result");
    }
}
