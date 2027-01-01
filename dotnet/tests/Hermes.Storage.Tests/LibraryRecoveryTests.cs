using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class LibraryInboxTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveClaimOutlivesItsConnectionAndDeadOwnerIsNeverRetried(bool deleteParent)
    {
        var entry = Stage();
        var original = _store.ReadLibraryItem(entry.Id)!;
        using var claimed = _store.ClaimLibraryItem(original);
        _store.Dispose();
        if (deleteParent) _peer.Delete(_id);
        var visible = Assert.Single(_peer.LibraryItems());
        Assert.Equal(LibraryStatus.Applying, visible.Status);
        Assert.Throws<InvalidOperationException>(() => _peer.RejectLibraryItem(_peer.ReadLibraryItem(entry.Id)!));
        using var observer = new SessionStore(Database, "work");
        Assert.Equal(LibraryStatus.Applying, observer.ReadLibraryItem(entry.Id)!.Item.Status);
        Assert.Throws<ObjectDisposedException>(() => _store.FinishLibraryItem(claimed, LibraryStatus.Applied));
        claimed.Dispose();
        var recovered = observer.ReadLibraryItem(entry.Id)!;
        Assert.Equal(LibraryStatus.Interrupted, recovered.Item.Status);
        Assert.Equal(original.Payload.ToArray(), recovered.Payload.ToArray());
        Assert.False(recovered.Corrupt);
        Assert.Throws<InvalidOperationException>(() => observer.ClaimLibraryItem(recovered));
        Assert.Throws<InvalidOperationException>(() => _peer.ClaimLibraryItem(_peer.ReadLibraryItem(entry.Id)!));
        using var reopened = new SessionStore(Database, "work");
        var again = Assert.Single(reopened.LibraryItems());
        Assert.Equal(recovered.Item, again);
        using var foreign = new SessionStore(Database, "personal");
        Assert.Null(foreign.ReadLibraryItem(entry.Id));
        var dismissed = observer.RejectLibraryItem(recovered);
        Assert.Equal(LibraryStatus.Dismissed, dismissed.Status);
        Assert.Equal(0, dismissed.Bytes);
        Assert.Empty(_peer.LibraryItems());
        Assert.Empty(_peer.ReadLibraryItem(entry.Id)!.Payload);
        Assert.Equal(0L, Sql("SELECT count(*) FROM messages"));
    }

    [Fact]
    public void AbandonedTicketDoesNotInterruptASiblingOrAllowStaleEdits()
    {
        var first = Stage();
        var second = Stage();
        var third = Stage();
        var before = _store.ReadLibraryItem(first.Id)!;
        using var one = _store.ClaimLibraryItem(before);
        using var two = _store.ClaimLibraryItem(_store.ReadLibraryItem(second.Id)!);
        one.Dispose();
        Assert.Equal([LibraryStatus.Interrupted, LibraryStatus.Applying, LibraryStatus.Pending],
            _peer.LibraryItems().Select(x => x.Status));
        Assert.Throws<InvalidOperationException>(() => _store.FinishLibraryItem(one, LibraryStatus.Applied));
        Assert.Throws<InvalidOperationException>(() => _store.RejectLibraryItem(before));
        _peer.Delete(_id);
        Assert.Null(_peer.ReadLibraryItem(third.Id));
        Assert.Equal(LibraryStatus.Applied, _store.FinishLibraryItem(two, LibraryStatus.Applied).Status);
        Assert.Equal(LibraryStatus.Interrupted, Assert.Single(_peer.LibraryItems()).Status);
        Assert.Equal(LibraryStatus.Dismissed, _peer.RejectLibraryItem(_peer.ReadLibraryItem(first.Id)!).Status);
        Assert.Equal(2, _peer.LibraryItems(includeSettled: true).Count);
    }

    [Fact]
    public void FailedReceiptTransactionLeavesTheFullJournalAndCanOnlyBeDismissed()
    {
        var entry = Stage();
        var review = _store.ReadLibraryItem(entry.Id)!;
        using var claim = _store.ClaimLibraryItem(review);
        Sql("""
            CREATE TRIGGER reject_receipt BEFORE UPDATE ON library_inbox
            WHEN new.status>=3 BEGIN SELECT RAISE(ABORT,'fixture interrupted'); END;
            """);
        Assert.Throws<SqliteException>(() => _store.FinishLibraryItem(claim, LibraryStatus.Applied));
        Assert.Equal(LibraryStatus.Applying, _peer.ReadLibraryItem(entry.Id)!.Item.Status);
        claim.Dispose();
        Sql("DROP TRIGGER reject_receipt");
        var recovered = _peer.ReadLibraryItem(entry.Id)!;
        Assert.Equal(LibraryStatus.Interrupted, recovered.Item.Status);
        Assert.Equal(review.Payload.ToArray(), recovered.Payload.ToArray());
        Assert.Throws<InvalidOperationException>(() => _peer.ClaimLibraryItem(recovered));
        Assert.Equal(LibraryStatus.Dismissed, _peer.RejectLibraryItem(recovered).Status);
    }

    [Fact]
    public void ExplicitInterruptionLeavesEvidenceWhileARejectionDropsBothImages()
    {
        var rejected = Stage();
        var approved = Stage();
        var current = _peer.ReadLibraryItem(rejected.Id)!;
        Assert.Equal(LibraryStatus.Rejected, _store.RejectLibraryItem(_store.ReadLibraryItem(rejected.Id)!).Status);
        Assert.Empty(_peer.ReadLibraryItem(rejected.Id)!.Payload);
        Assert.Throws<InvalidOperationException>(() => _peer.ClaimLibraryItem(current));
        using var claim = _store.ClaimLibraryItem(_store.ReadLibraryItem(approved.Id)!);
        var interrupted = _store.FinishLibraryItem(claim, LibraryStatus.Interrupted);
        Assert.Equal(approved.Bytes, interrupted.Bytes);
        Assert.Equal(LibraryStatus.Interrupted, interrupted.Status);
        var evidence = _peer.ReadLibraryItem(approved.Id)!;
        Assert.Equal(interrupted, evidence.Item);
        Assert.Equal(Notes(), evidence.Payload.ToArray());
        Assert.Throws<InvalidOperationException>(() => _peer.ClaimLibraryItem(evidence));
    }

    [Fact]
    public void CorrectlySizedReplacementOrACopiedChecksumCannotAuthorizeAnotherPlan()
    {
        var first = Stage();
        var second = _store.StageLibraryItem(_id, "review", _memory, Notes("different row"));
        var reviewed = _store.ReadLibraryItem(first.Id)!;
        Sql("""
            UPDATE library_inbox SET (payload,checksum)=(
                SELECT payload,checksum FROM library_inbox WHERE id=$other) WHERE id=$id
            """, ("other", second.Id), ("id", first.Id));
        Assert.Throws<InvalidOperationException>(() => _store.ClaimLibraryItem(reviewed));
        Assert.Throws<InvalidOperationException>(() => _store.RejectLibraryItem(reviewed));
        var damaged = _peer.ReadLibraryItem(first.Id)!;
        Assert.True(damaged.Corrupt);
        Assert.Empty(damaged.Payload);
        Assert.Throws<InvalidDataException>(() => _peer.ClaimLibraryItem(damaged));
        Sql("UPDATE library_inbox SET payload=$bytes WHERE id=$id", ("bytes", Notes("different xxx")), ("id", first.Id));
        Assert.Throws<InvalidOperationException>(() => _peer.RejectLibraryItem(damaged));
        Assert.Equal(LibraryStatus.Rejected, _store.RejectLibraryItem(_store.ReadLibraryItem(first.Id)!).Status);
        Assert.False(_peer.ReadLibraryItem(second.Id)!.Corrupt);
    }

    [Fact]
    public void OversizedCorruptBlobsStayOutOfManagedMemoryAndCanBeRemoved()
    {
        var item = Stage();
        Sql("PRAGMA ignore_check_constraints=ON; UPDATE library_inbox SET payload=zeroblob(8388608)");
        long before = GC.GetAllocatedBytesForCurrentThread();
        var broken = _peer.ReadLibraryItem(item.Id)!;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024 * 1024, $"Read allocated {allocated:N0} bytes.");
        Assert.True(broken.Corrupt);
        Assert.Empty(broken.Payload);
        Assert.Throws<InvalidDataException>(() => _peer.ClaimLibraryItem(broken));
        Assert.Equal(LibraryStatus.Rejected, _peer.RejectLibraryItem(broken).Status);
    }

    [Fact]
    public void ReserveAndSettlementCheckTheExactStoredTicketAndBytes()
    {
        var entry = Stage();
        using var claim = _store.ClaimLibraryItem(_store.ReadLibraryItem(entry.Id)!);
        var original = Assert.IsType<string>(Sql("SELECT ticket FROM library_inbox"));
        Sql("UPDATE library_inbox SET ticket=$ticket", ("ticket", Guid.NewGuid().ToString("N")));
        Assert.Throws<InvalidOperationException>(() => _store.FinishLibraryItem(claim, LibraryStatus.Applied));
        Assert.Equal(LibraryStatus.Applying, _peer.ReadLibraryItem(entry.Id)!.Item.Status);
        Sql("UPDATE library_inbox SET ticket=$ticket", ("ticket", original));
        Assert.Equal(LibraryStatus.Applying, _peer.ReadLibraryItem(entry.Id)!.Item.Status);
        claim.Dispose();
        Assert.Equal(LibraryStatus.Interrupted, _peer.ReadLibraryItem(entry.Id)!.Item.Status);
        var second = Stage();
        using var next = _store.ClaimLibraryItem(_store.ReadLibraryItem(second.Id)!);
        Sql("UPDATE library_inbox SET payload=x'7B7D' WHERE id=$id", ("id", second.Id));
        Assert.Throws<InvalidOperationException>(() => _store.FinishLibraryItem(next, LibraryStatus.Applied));
        next.Dispose();
        var damaged = _peer.ReadLibraryItem(second.Id)!;
        Assert.True(damaged.Corrupt);
        Assert.Equal(LibraryStatus.Interrupted, damaged.Item.Status);
        Assert.Equal(LibraryStatus.Dismissed, _peer.RejectLibraryItem(damaged).Status);
    }
}
