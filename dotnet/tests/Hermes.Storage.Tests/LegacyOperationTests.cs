using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class LibraryInboxTests
{
    private void LeaveVersionOneReferences()
    {
        _store.Append(_id, new("user", "preserved conversation"));
        var entry = Stage();
        using (var claim = _store.ClaimLibraryItem(_store.ReadLibraryItem(entry.Id)!)) { }
        _store.StartWorkers(_id, 2);
        var (session, route) = _store.ReadSideDestination(_id);
        using (var held = _store.TryStartSideExecution(session, route, SideJobKind.Background, "example",
            null, null, null, null))
            Assert.NotNull(held);
        using (var other = new SessionStore(Database, "personal"))
        {
            string shared = other.Create(apiManaged: true).Id;
            other.Append(shared, new("user", "unrelated history"));
            other.StartApiWorkers(shared, null, 1);
        }
        _store.Dispose();
        _peer.Dispose();
        Sql("""
            DROP TRIGGER lifetime_worker_start; DROP TRIGGER lifetime_worker_end;
            DROP TRIGGER lifetime_side_start; DROP TRIGGER lifetime_side_end;
            DROP TRIGGER lifetime_execution_start; DROP TRIGGER lifetime_execution_end;
            DROP TRIGGER lifetime_library_claim;
            DROP INDEX worker_owner; DROP INDEX side_owner; DROP INDEX side_ticket;
            DROP INDEX execution_ticket; DROP INDEX library_ticket;
            DROP TABLE legacy_lifetimes; DROP TABLE lifetime_markers;
            PRAGMA user_version=1;
            """);
        foreach (var marker in Directory.GetFiles(_root.FullName, "*.hermes-live-*")) File.Delete(marker);
    }

    [Fact]
    public void UpgradeReservesUnverifiableEntriesUntilTheSameStoreReviewsAndInterruptsThem()
    {
        LeaveVersionOneReferences();
        Assert.Equal(1L, Sql("PRAGMA user_version"));
        using (var first = new SessionStore(Database, "work"))
        {
            Assert.Equal(2L, Sql("PRAGMA user_version"));
            Assert.Equal(0, first.InterruptWorkers(_id));
            Assert.All(first.Workers(_id), item => Assert.Equal(WorkerStatus.Running, item.Status));
            Assert.Equal(SideJobStatus.Running, Assert.Single(first.SideJobs(_id)).Status);
            Assert.Equal(LibraryStatus.Applying, Assert.Single(first.LibraryItems()).Status);
            Assert.Throws<InvalidOperationException>(() => first.StartWorkers(_id, 1));
        }

        using var owner = new SessionStore(Database, "work");
        using var peer = new SessionStore(Database, "work");
        using var unrelated = new SessionStore(Database, "personal");
        var review = owner.ReviewLegacyOperations();
        Assert.Equal((2, 1, 1, 1, 5), (review.Workers, review.SideJobs, review.ExecutionSlots,
            review.LibraryClaims, review.Total));
        Assert.Equal(1, unrelated.ReviewLegacyOperations().Total);
        Assert.Throws<InvalidOperationException>(() => peer.InterruptLegacyOperations(review));
        string sibling = peer.Create().Id;
        peer.Append(sibling, new("user", "new work"));
        var live = Assert.Single(peer.StartWorkers(sibling, 1));
        Assert.Equal(5, owner.InterruptLegacyOperations(review));
        Assert.Equal(0, owner.ReviewLegacyOperations().Total);
        Assert.Equal(1, unrelated.ReviewLegacyOperations().Total);
        Assert.Throws<InvalidOperationException>(() => owner.InterruptLegacyOperations(review));
        Assert.Equal(0L, Sql("SELECT count(*) FROM side_executions"));
        Assert.Equal(live, Assert.Single(owner.Workers(sibling)));
        Assert.All(owner.Workers(_id), item => Assert.Equal(WorkerStatus.Interrupted, item.Status));
        Assert.Equal(SideJobStatus.Interrupted, Assert.Single(owner.SideJobs(_id)).Status);
        Assert.Equal("preserved conversation", Assert.Single(owner.Messages(_id)).Content);
        var evidence = owner.ReadLibraryItem(Assert.Single(owner.LibraryItems()).Id)!;
        Assert.Equal(LibraryStatus.Interrupted, evidence.Item.Status);
        Assert.Equal(Notes(), evidence.Payload.ToArray());
        Assert.Throws<InvalidOperationException>(() => owner.ClaimLibraryItem(evidence));
        Assert.Equal(1, unrelated.InterruptLegacyOperations(unrelated.ReviewLegacyOperations()));
        Assert.Equal(0L, Sql("SELECT count(*) FROM legacy_lifetimes"));
        using var reopened = new SessionStore(Database, "work");
        Assert.Equal(0, reopened.ReviewLegacyOperations().Total);
    }

    [Fact]
    public void ConcurrentRemovalInvalidatesTheEntireReviewAndNewerSchemasStayUntouched()
    {
        LeaveVersionOneReferences();
        using (var owner = new SessionStore(Database, "work"))
        using (var peer = new SessionStore(Database, "work"))
        {
            var review = owner.ReviewLegacyOperations();
            peer.Delete(_id);
            Assert.Throws<InvalidOperationException>(() => owner.InterruptLegacyOperations(review));
            Assert.Equal(LibraryStatus.Applying, Assert.Single(owner.LibraryItems()).Status);
            var revised = owner.ReviewLegacyOperations();
            Assert.Equal(1, revised.Total);
            Assert.Equal(1, owner.InterruptLegacyOperations(revised));
            Assert.Equal(LibraryStatus.Interrupted, Assert.Single(owner.LibraryItems()).Status);
        }
        Sql("PRAGMA user_version=99");
        Assert.Throws<InvalidDataException>(() => new SessionStore(Database, "work"));
        Assert.Equal(99L, Sql("PRAGMA user_version"));
    }

    [Fact]
    public void AnOlderInitializerResettingOnlyTheHeaderCannotReclassifyNewWork()
    {
        _store.Append(_id, new("user", "question"));
        var worker = Assert.Single(_store.StartWorkers(_id, 1));
        Sql("PRAGMA user_version=1");
        using var upgraded = new SessionStore(Database, "work");
        Assert.Equal(0, upgraded.ReviewLegacyOperations().Total);
        Assert.Equal(0, upgraded.InterruptLegacyOperations(upgraded.ReviewLegacyOperations()));
        Assert.Equal(worker, Assert.Single(upgraded.Workers(_id)));
        Sql("DELETE FROM lifetime_markers");
        Assert.Throws<IOException>(() => _store.StartWorkers(_id, 1));
        _store.Dispose();
        Assert.Equal(0, upgraded.InterruptWorkers(_id));
        Assert.Equal(0, upgraded.ReviewLegacyOperations().Total);
        Assert.Equal(worker, Assert.Single(upgraded.Workers(_id)));
    }

    [Fact]
    public void EvenAnOlderConnectionOpenedBeforeTheUpgradeCannotReleaseNewOwners()
    {
        LeaveVersionOneReferences();
        using var legacy = new SqliteConnection($"Data Source={Database};Pooling=False");
        legacy.Open();
        using var earlier = legacy.CreateCommand();
        earlier.CommandText = "UPDATE worker_outcomes SET status=4,owner=NULL,finished=started WHERE status=0";
        earlier.Prepare();
        using var owner = new SessionStore(Database, "work");
        owner.InterruptLegacyOperations(owner.ReviewLegacyOperations());
        var workers = owner.StartWorkers(_id, 2);
        var (session, route) = owner.ReadSideDestination(_id);
        using var held = owner.TryStartSideExecution(session, route, SideJobKind.Background, "example",
            null, null, null, null);
        Assert.NotNull(held);
        var mode = owner.GetLibraryMode("memory");
        var proposal = owner.StageLibraryItem(_id, "chat", mode, Notes());
        using var claim = owner.ClaimLibraryItem(owner.ReadLibraryItem(proposal.Id)!);

        Assert.Throws<SqliteException>(() => earlier.ExecuteNonQuery());
        foreach (string sql in new[]
        {
            "UPDATE side_jobs SET status=5,owner=NULL,ticket=NULL,finished=started WHERE status=0",
            "DELETE FROM side_executions",
            "UPDATE library_inbox SET status=2,ticket=NULL WHERE status=1",
            "INSERT INTO side_executions SELECT session_id,api,lower(hex(randomblob(16))) FROM side_executions"
        })
        {
            earlier.CommandText = sql;
            var failure = Assert.Throws<SqliteException>(() => earlier.ExecuteNonQuery());
            Assert.Contains("Close all Hermes clients", failure.Message);
        }
        Assert.Equal(workers, owner.Workers(_id).Where(item => item.Status == WorkerStatus.Running));
        Assert.Equal(SideJobStatus.Running, owner.SideJob(_id, held.Id)!.Status);
        Assert.Equal(1L, Sql("SELECT count(*) FROM side_executions"));
        Assert.Equal(claim.Item, owner.ReadLibraryItem(proposal.Id)!.Item);
        Assert.Equal(0, owner.ReviewLegacyOperations().Total);
    }
}
