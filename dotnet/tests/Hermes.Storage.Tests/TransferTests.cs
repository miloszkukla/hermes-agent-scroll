using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class TransferTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Hermes-Transfer-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private string Recipient => Path.Combine(_root.FullName, "recipient.db");
    private readonly TransferPeer _peer = new("918", "41", "41", "7", Guid.NewGuid().ToString("N"));
    private readonly SessionRoute _route = new("local", "http://localhost");
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private DateTimeOffset Now() => _now;
    public void Dispose() => _root.Delete(true);

    private TransferHome Pin(SessionStore store)
    {
        var candidate = store.StageHome(_peer, Guid.NewGuid().ToString("N"), Now);
        return store.PinHome(candidate, Now);
    }

    private TransferEntry Begin(SessionStore store)
    {
        Pin(store);
        string id = store.Create("Private").Id;
        store.Append(id, new("user", "Original"));
        var item = store.PreviewTransfer(id, "Share only this line.", Now());
        return store.OfferTransfer(item, Now);
    }

    [Fact]
    public void PermissionsDoNotMoveWithRawDatabaseOrSidecarCopies()
    {
        TransferEntry item;
        using (var store = new SessionStore(Database)) item = Begin(store);
        using (var same = new SessionStore(Database)) Assert.Equal(item, same.Transfers(Now()).Offer);
        using (var other = new SessionStore(Database, "different")) Assert.Null(other.Transfers(Now()).Home);

        string marker = Assert.Single(Directory.GetFiles(_root.FullName, "*.transfer.hermes-live-*"));
        File.Copy(Database, Recipient);
        File.Copy(marker, Recipient + marker[Database.Length..]);
        using (var clone = new SessionStore(Recipient))
        {
            Assert.Null(clone.Transfers(Now()).Home);
            Assert.Null(clone.Transfers(Now()).Offer);
            Assert.Throws<InvalidOperationException>(() => clone.OfferTransfer(item, Now));
            Assert.NotEqual(item.Home.Authority, Pin(clone).Authority);
            Assert.Null(clone.Transfers(Now()).Offer);
        }
        File.Move(marker, marker + ".moved");
        File.Copy(marker + ".moved", marker);
        using var replaced = new SessionStore(Database);
        Assert.Null(replaced.Transfers(Now()).Home);
        Assert.Throws<InvalidOperationException>(() => replaced.PreviewTransfer(item.Source.Id, "stale", Now()));
    }

    [Fact]
    public void PinAndRevocationRequireTheExactRevisionAndResetOutstandingConsent()
    {
        using var store = new SessionStore(Database);
        using var other = new SessionStore(Database);
        var item = Begin(store);
        var action = Guid.NewGuid().ToString("N");
        var replacement = other.StageHome(_peer with { Topic = null }, action, Now);
        Assert.Equal(replacement, store.StageHome(_peer with { Topic = null }, action, Now));
        Assert.Throws<InvalidOperationException>(() => store.StageHome(_peer, action, Now));
        var pending = store.StageHome(_peer, "second", Now);
        var current = other.PinHome(replacement, Now);
        Assert.True(current.Revision > item.Home.Revision);
        Assert.Throws<InvalidOperationException>(() => store.PinHome(pending, Now));
        Assert.Throws<InvalidOperationException>(() => store.RevokeHome(item.Home));
        Assert.Null(store.Transfers(Now()).Offer);
        Assert.Empty(store.Transfers(Now()).Candidates);
        Assert.Throws<InvalidOperationException>(() => store.OfferTransfer(item, Now));
        store.RevokeHome(current);
        Assert.Null(other.Transfers(Now()).Home);
    }

    [Fact]
    public void TimesAreCheckedAgainBeforeFinalCommitAndFailureDoesNotPublish()
    {
        using var store = new SessionStore(Database);
        var candidate = store.StageHome(_peer, "claim", Now);
        _now = candidate.Expires!.Value;
        Assert.Empty(store.Transfers(Now()).Candidates);
        Assert.Throws<InvalidOperationException>(() => store.PinHome(candidate, Now));
        var item = Begin(store);
        var route = new TransferRoute(1, null, "same");
        int calls = 0;
        Assert.Throws<InvalidOperationException>(() => store.PullTransfer(item, route,
            () => ++calls == 1 ? _now : item.Expires, () => throw new Exception("No disclosure expected.")));
        Assert.Null(store.Transfers(Now()).Offer!.Route);
        store.PullTransfer(item, route, Now, () => true);
        _now = item.Expires;
        Assert.Null(store.Transfers(Now()).Offer);
        Assert.Throws<InvalidOperationException>(() => store.AcceptTransfer(item with { Route = route }, route, Now,
            () => throw new Exception("No creation expected."), (_, _) => false));
    }

    [Fact]
    public void OnlyOneConcurrentOfferAndOneConcurrentPinCanCommit()
    {
        using var left = new SessionStore(Database);
        using var right = new SessionStore(Database);
        var candidate = left.StageHome(_peer, "claim", Now);
        int wins = 0;
        void Attempt(Action operation)
        {
            try { operation(); Interlocked.Increment(ref wins); }
            catch (InvalidOperationException) { }
        }
        Parallel.Invoke(() => Attempt(() => left.PinHome(candidate, Now)), () => Attempt(() => right.PinHome(candidate, Now)));
        Assert.Equal(1, wins);
        var id = left.Create().Id;
        var a = left.PreviewTransfer(id, "first", Now());
        var b = right.PreviewTransfer(id, "second", Now());
        wins = 0;
        Parallel.Invoke(() => Attempt(() => left.OfferTransfer(a, Now)), () => Attempt(() => right.OfferTransfer(b, Now)));
        Assert.Equal(1, wins);
        Assert.Contains(left.Transfers(Now()).Offer!.Id, new[] { a.Id, b.Id });
    }

    [Fact]
    public void ConcurrentConfirmationsPublishAndCreateExactlyOnce()
    {
        using var left = new SessionStore(Database);
        using var right = new SessionStore(Database);
        using var first = new SessionStore(Recipient);
        using var second = new SessionStore(Recipient);
        var pending = Begin(left);
        var route = first.RecipientRoute(3, null);
        left.PullTransfer(pending, route, Now, () => true);
        var item = left.Transfers(Now()).Offer!;
        var published = new System.Collections.Concurrent.ConcurrentBag<string>();
        int wins = 0;
        void Confirm(SessionStore source, SessionStore target)
        {
            try
            {
                source.AcceptTransfer(item, route, Now, () => target.CreateTransferOnce(item, "model", _route, Now),
                    (id, recheck) =>
                    {
                        recheck();
                        published.Add(id);
                        return true;
                    });
                Interlocked.Increment(ref wins);
            }
            catch (InvalidOperationException) { }
        }
        Parallel.Invoke(() => Confirm(left, first), () => Confirm(right, second));
        Assert.Equal(1, wins);
        Assert.Null(left.Transfers(Now()).Offer);
        var session = Assert.Single(first.List());
        Assert.Equal(session.Id, Assert.Single(published));
        Assert.Equal(SessionStore.TransferPrefix + item.Note, Assert.Single(second.Messages(session.Id)).Content);
    }

    [Fact]
    public void SourceMustRemainPrivateActiveUnqueuedAndAtTheExactReviewedTail()
    {
        using var store = new SessionStore(Database);
        var item = Begin(store);
        var id = item.Source.Id;
        var api = store.Create("API", apiManaged: true);
        Assert.Throws<InvalidOperationException>(() => store.PreviewTransfer(api.Id, "other", Now()));
        var route = new TransferRoute(1, null, "same");
        var input = store.EnqueueInput(id, "held", []);
        Assert.Throws<InvalidOperationException>(() => store.PullTransfer(item, route, Now, () => true));
        store.RemoveQueuedInput(id, input.Id);
        store.Archive(id, true);
        store.Archive(id, false);
        Assert.Throws<InvalidOperationException>(() => store.PullTransfer(item, route, Now, () => true));
        store.CancelTransfer(item);
        Assert.Throws<InvalidOperationException>(() => store.PreviewTransfer(api.Id, "other", Now()));
        var next = store.PreviewTransfer(id, "new", Now());
        store.Append(id, new("assistant", "late"));
        Assert.Throws<InvalidOperationException>(() => store.OfferTransfer(next, Now));
    }

    [Fact]
    public void CreationAndReceiptCommitTogetherAndDeletedOrEditedSessionsCannotBeRecreated()
    {
        using var store = new SessionStore(Database);
        var pending = Begin(store);
        TransferEntry pulled;
        string created;
        using (var recipient = new SessionStore(Recipient))
        {
            var route = recipient.RecipientRoute(3, null);
            store.PullTransfer(pending, route, Now, () => true);
            pulled = Assert.IsType<TransferEntry>(store.Transfers(Now()).Offer);
            int guards = 0;
            Assert.Throws<InvalidOperationException>(() => recipient.CreateTransferOnce(pulled, "model", _route,
                () => ++guards == 1 ? _now : pulled.Expires));
            Assert.Empty(recipient.List());
            created = recipient.CreateTransferOnce(pulled, "model", _route, Now);
            Assert.Equal(SessionStore.TransferPrefix + pulled.Note, Assert.Single(recipient.Messages(created)).Content);
        }
        using var reopened = new SessionStore(Recipient);
        Assert.Equal(created, reopened.CreateTransferOnce(pulled, "model", _route, Now));
        Assert.Throws<InvalidOperationException>(() => reopened.CreateTransferOnce(pulled with { Note = "changed" }, "model", _route, Now));
        Assert.Throws<InvalidOperationException>(() => reopened.CreateTransferOnce(pulled, "different", _route, Now));
        reopened.Append(created, new("user", "changed"));
        Assert.Throws<InvalidOperationException>(() => reopened.CreateTransferOnce(pulled, "model", _route, Now));
        reopened.Delete(created);
        Assert.Throws<InvalidOperationException>(() => reopened.CreateTransferOnce(pulled, "model", _route, Now));
        Assert.Empty(reopened.List());
    }

    [Fact]
    public void AModifiedStoredNoteCannotBeDisclosed()
    {
        using var store = new SessionStore(Database);
        var item = Begin(store);
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var tamper = db.CreateCommand();
        tamper.CommandText = "UPDATE transfer_offers SET note='different'";
        tamper.ExecuteNonQuery();
        Assert.Throws<InvalidOperationException>(() => store.PullTransfer(item, new(1, null, "same"), Now,
            () => throw new Exception("No disclosure expected.")));
    }
}
