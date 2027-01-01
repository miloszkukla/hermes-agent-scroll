using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class LibraryInboxTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesLibrary-");
    private readonly SessionStore _store, _peer;
    private readonly string _id;
    private readonly LibraryMode _memory;
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public LibraryInboxTests()
    {
        _store = new SessionStore(Database, "work");
        _peer = new SessionStore(Database, "work");
        _id = _store.Create("Private").Id;
        _memory = _store.SetLibraryMode(_store.GetLibraryMode("memory"), true);
    }

    public void Dispose()
    {
        _peer.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    private object? Sql(string sql, params (string Key, object Value)[] values)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = sql;
        foreach (var (key, value) in values) query.Parameters.AddWithValue("$" + key, value);
        return query.ExecuteScalar();
    }

    private sealed record Image(string Path, byte[]? Before, byte[]? After);

    private static byte[] Plan(string area, params Image[] files) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            Area = area, Target = area == "memory" ? "user" : "sample", Category = (string?)null,
            Action = "update", Files = files, Teaching = false, Identity = new string('a', 64)
        });

    private static byte[] Notes(string text = "proposed note") =>
        Plan("memory", new Image("memories/USER.md", [.. Encoding.UTF8.Preamble, .. "before\r\n"u8],
            [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)]));

    private LibraryItem Stage(string origin = "chat") => _store.StageLibraryItem(_id, origin, _memory, Notes());

    [Fact]
    public void ModesUseExactRevisionsAndDoNotAuthorizeCallsAcrossStoresOrAreas()
    {
        var other = _peer.GetLibraryMode("memory");
        Assert.True(other.Enabled);
        Assert.Equal(1, other.Revision);
        Assert.Equal(_memory, _store.SetLibraryMode(_memory, true));
        Assert.False(_store.GetLibraryMode("skills").Enabled);
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.GetLibraryMode("other"));
        Assert.Throws<InvalidOperationException>(() => _peer.SetLibraryMode(_memory, false));
        Assert.Throws<InvalidOperationException>(() => _peer.StageLibraryItem(_id, "chat", _memory, Notes()));
        var entry = Stage();
        var stale = _store.ReadLibraryItem(entry.Id)!;
        var disabled = _peer.SetLibraryMode(other, false);
        Assert.Equal(2, disabled.Revision);
        Assert.False(disabled.Enabled);
        Assert.Throws<InvalidOperationException>(() => _store.SetLibraryMode(_memory, false));
        Assert.Throws<InvalidOperationException>(() => _store.StageLibraryItem(_id, "chat", _memory, Notes()));
        Assert.Throws<InvalidOperationException>(() => _peer.StageLibraryItem(_id, "chat", disabled, Notes()));
        Assert.Throws<InvalidOperationException>(() => _store.ClaimLibraryItem(stale));
        using var claim = _store.ClaimLibraryItem(_store.ReadLibraryItem(entry.Id)!);
        Assert.Equal(LibraryStatus.Applied, _store.FinishLibraryItem(claim, LibraryStatus.Applied).Status);
        _peer.SetLibraryMode(disabled, true);
        Assert.Throws<InvalidOperationException>(() => Stage());
        using var reopened = new SessionStore(Database, "work");
        Assert.Equal(3, reopened.GetLibraryMode("memory").Revision);
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.LibraryItems("system"));
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("learn")]
    [InlineData("review")]
    public void StagingPinsExactBytesAndKeepsProposalsOutOfOrdinaryChatSurfaces(string origin)
    {
        var before = _store.Get(_id);
        var source = Notes("private payload 🪶\r\n\nnext line");
        var expected = source.ToArray();
        var entry = _store.StageLibraryItem(_id, origin, _memory, source);
        Array.Fill(source, (byte)0);
        Assert.True(Guid.TryParseExact(entry.Id, "N", out _));
        Assert.Equal(entry, Assert.Single(_peer.LibraryItems("memory")));
        Assert.Equal(_id, entry.SessionId);
        Assert.Equal(origin, entry.Origin);
        Assert.Equal(LibraryStatus.Pending, entry.Status);
        Assert.Equal(expected.Length, entry.Bytes);
        Assert.Empty(_peer.LibraryItems("skills"));
        Assert.Equal(before, _peer.Get(_id));
        Assert.Empty(_peer.Messages(_id));
        Assert.Empty(_peer.QueuedInputs(_id));
        Assert.Empty(_peer.Search("private payload"));
        Assert.DoesNotContain("private payload", _peer.ExportJson(_id));
        Assert.DoesNotContain("proposed note", JsonSerializer.Serialize(_peer.LibraryItems()));
        var reviewed = _peer.ReadLibraryItem(entry.Id)!;
        Assert.False(reviewed.Corrupt);
        Assert.Equal(expected, reviewed.Payload.ToArray());
        var copy = reviewed.Payload.ToArray();
        Array.Fill(copy, (byte)1);
        using var claim = _peer.ClaimLibraryItem(reviewed);
        Assert.Equal(expected, claim.Payload.ToArray());
        Assert.Equal(LibraryStatus.Applying, claim.Item.Status);
        Assert.Equal(claim.Item, Assert.Single(_store.LibraryItems()));
        var result = _peer.FinishLibraryItem(claim, LibraryStatus.Applied);
        Assert.Equal(0, result.Bytes);
        Assert.Equal(LibraryStatus.Applied, result.Status);
        Assert.Empty(_store.LibraryItems());
        Assert.Equal(result, Assert.Single(_store.LibraryItems(includeSettled: true)));
        Assert.Empty(_store.ReadLibraryItem(entry.Id)!.Payload);
        Assert.Equal(0L, Sql("SELECT count(*) FROM library_inbox WHERE payload IS NOT NULL OR checksum IS NOT NULL OR ticket IS NOT NULL"));
    }

    [Fact]
    public void PendingCardsAreStrictlyProfileAndPrivateParentBound()
    {
        var entry = Stage();
        var shared = _store.Create("shared", apiManaged: true);
        _store.Append(_id, new("user", "committed"));
        var copy = _store.Branch(_id);
        Assert.DoesNotContain(_store.LibraryItems(), item => item.SessionId == copy.Id);
        using var other = new SessionStore(Database, "home");
        Assert.False(other.GetLibraryMode("memory").Enabled);
        var ownMode = other.SetLibraryMode(other.GetLibraryMode("memory"), true);
        Assert.Empty(other.LibraryItems(includeSettled: true));
        Assert.Null(other.ReadLibraryItem(entry.Id));
        Assert.Null(_store.ReadLibraryItem("invalid"));
        Assert.Throws<KeyNotFoundException>(() => other.StageLibraryItem(_id, "chat", ownMode, Notes()));
        Assert.Throws<KeyNotFoundException>(() => _store.StageLibraryItem(other.Create().Id, "chat", _memory, Notes()));
        Assert.Throws<KeyNotFoundException>(() => _store.StageLibraryItem(shared.Id, "chat", _memory, Notes()));
        Assert.Throws<ArgumentOutOfRangeException>(() => Stage("api"));
        Assert.Throws<InvalidOperationException>(() => other.RejectLibraryItem(_store.ReadLibraryItem(entry.Id)!));
        var review = _store.ReadLibraryItem(entry.Id)!;
        _peer.Archive(_id, true);
        Assert.Throws<InvalidOperationException>(() => Stage());
        Assert.Throws<InvalidOperationException>(() => _store.ClaimLibraryItem(_store.ReadLibraryItem(entry.Id)!));
        _peer.Archive(_id, false);
        Assert.Throws<InvalidOperationException>(() => _store.ClaimLibraryItem(review));
        _peer.Delete(_id);
        Assert.Null(_store.ReadLibraryItem(entry.Id));
        Assert.Empty(_store.LibraryItems(includeSettled: true));
    }

    [Fact]
    public async Task SimultaneousClientsAdmitExactlyOnePublisherAndNeitherCanReplay()
    {
        var entry = Stage();
        var first = _store.ReadLibraryItem(entry.Id)!;
        var second = _peer.ReadLibraryItem(entry.Id)!;
        using var start = new ManualResetEventSlim(false);
        Task<LibraryClaim?> Try(SessionStore store, LibraryReview review) => Task.Run(() =>
        {
            start.Wait(Token);
            try { return store.ClaimLibraryItem(review); }
            catch (InvalidOperationException) { return null; }
        }, Token);
        var a = Try(_store, first);
        var b = Try(_peer, second);
        start.Set();
        var claims = await Task.WhenAll(a, b);
        using var winner = Assert.Single(claims.OfType<LibraryClaim>());
        var (owner, observer) = claims[0] == null ? (_peer, _store) : (_store, _peer);
        Assert.Throws<InvalidOperationException>(() => _store.RejectLibraryItem(first));
        Assert.Throws<InvalidOperationException>(() => _peer.RejectLibraryItem(second));
        Assert.Throws<InvalidOperationException>(() => observer.FinishLibraryItem(winner, LibraryStatus.Applied));
        Assert.Throws<ArgumentOutOfRangeException>(() => owner.FinishLibraryItem(winner, LibraryStatus.Pending));
        var active = observer.ReadLibraryItem(entry.Id)!;
        Assert.Throws<InvalidOperationException>(() => observer.RejectLibraryItem(active));
        Assert.Throws<InvalidOperationException>(() => observer.ClaimLibraryItem(active));
        var settled = owner.FinishLibraryItem(winner, LibraryStatus.Conflict);
        Assert.Equal(LibraryStatus.Conflict, settled.Status);
        Assert.Throws<InvalidOperationException>(() => owner.FinishLibraryItem(winner, LibraryStatus.Applied));
        var receipt = observer.ReadLibraryItem(entry.Id)!;
        Assert.Empty(receipt.Payload);
        Assert.Throws<InvalidOperationException>(() => observer.ClaimLibraryItem(receipt));
        Assert.Throws<InvalidOperationException>(() => observer.RejectLibraryItem(receipt));
        Assert.Equal(settled, receipt.Item);
    }
}
