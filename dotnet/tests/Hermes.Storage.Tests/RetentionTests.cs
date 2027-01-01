using System.Text;
using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class RetentionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesRetention-");
    private const string Policy = """{"decision":"approved"}""";
    private readonly SessionStore _store;
    private readonly SessionStore _peer;
    private readonly SessionRoute _route = new("provider", "origin");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public RetentionTests()
    {
        _store = new SessionStore(Database, "work");
        Assert.True(_store.SetRetentionPolicy(null, Policy, () => true));
        _peer = new SessionStore(Database, "work");
    }

    public void Dispose()
    {
        _peer.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    private object? Sql(string text, string id)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False;Foreign Keys=True");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = text;
        query.Parameters.AddWithValue("$id", id);
        return query.ExecuteScalar();
    }

    private string Chat() => _store.CreateBound(null, null, "model", _route, interactive: true).Id;
    private IReadOnlyList<RetentionCandidate> Review() =>
        _store.ReviewRetention(DateTimeOffset.UtcNow, token: Token, archivedAfter: DateTimeOffset.UnixEpoch);

    private RetentionCandidate Archive(string id)
    {
        _store.ArchiveInteractive(id, true);
        return Assert.Single(Review(), row => row.Id == id);
    }

    [Fact]
    public void Only_new_explicitly_interactive_origins_and_fresh_local_archives_can_qualify()
    {
        var plain = _store.Create().Id;
        var automation = _store.CreateBound("New chat", null, "model", _route).Id;
        var original = _store.CreatePrivate("Existing", null, "model", _route).Id;
        var api = _store.Create(apiManaged: true).Id;
        var imported = _store.ImportJson("""[{"role":"user","content":"a"},{"role":"assistant","content":"b"}]""").Id;
        Assert.Equal(original, _store.CreatePrivate("Existing", null, "model", _route, openExisting: true, interactive: true).Id);
        foreach (string id in new[] { plain, automation, original, api, imported })
        {
            _store.ArchiveInteractive(id, true);
            Assert.Null(Sql("SELECT 1 FROM retention_origins WHERE session_id=$id", id));
        }
        string local = Chat();
        _store.Archive(local, true);
        _store.ArchiveInteractive(local, true);
        Assert.Empty(Review());
        _store.Archive(local, false);
        var item = Archive(local);
        _store.ArchiveInteractive(local, true);
        Assert.Equal(item.ArchivedAt, Assert.Single(Review()).ArchivedAt);
        using var reopened = new SessionStore(Database, "work");
        Assert.Equal(local, Assert.Single(reopened.ReviewRetention(DateTimeOffset.UtcNow, token: Token)).Id);
        string named = _store.CreatePrivate("Interactive", null, "model", _route, interactive: true).Id;
        Assert.Equal(named, Archive(named).Id);
    }

    [Fact]
    public void An_upgrade_or_restored_database_copy_cannot_infer_positive_origins()
    {
        string id = Chat();
        Archive(id);
        string restored = Path.Combine(_root.FullName, "copy.db");
        using (var source = new SqliteConnection($"Data Source={Database};Pooling=False"))
        using (var copy = new SqliteConnection($"Data Source={restored};Pooling=False"))
        {
            source.Open();
            copy.Open();
            source.BackupDatabase(copy);
        }
        using (var copy = new SessionStore(restored, "work"))
        {
            Assert.NotNull(copy.Get(id));
            Assert.False(copy.RetentionCapable);
            Assert.Null(copy.ReadRetentionPolicy());
            Assert.Empty(copy.ReviewRetention(DateTimeOffset.UtcNow, token: Token));
            copy.ArchiveInteractive(id, false);
            copy.ArchiveInteractive(id, true);
            Assert.Empty(copy.ReviewRetention(DateTimeOffset.UtcNow, token: Token));
        }
        Sql("DELETE FROM retention_origins WHERE session_id=$id", id);
        using var reopened = new SessionStore(Database, "work");
        reopened.ArchiveInteractive(id, false);
        reopened.ArchiveInteractive(id, true);
        Assert.Empty(Review());
    }

    [Fact]
    public void Positive_activation_is_exclusive_before_limiting_and_activity_must_also_be_old()
    {
        var old = Archive(Chat());
        var fresh = Archive(Chat());
        var newer = Archive(Chat());
        var floor = DateTimeOffset.UtcNow.AddDays(-40);
        void Age(string id, DateTimeOffset time)
        {
            Sql($"""
                UPDATE sessions SET created={time.UtcTicks - 1},updated={time.UtcTicks} WHERE id=$id;
                UPDATE retention_origins SET created={time.UtcTicks - 1},archived_at={time.UtcTicks} WHERE session_id=$id;
                """, id);
        }
        Age(old.Id, floor);
        Age(fresh.Id, floor.AddDays(1));
        Age(newer.Id, floor.AddDays(2));
        var through = floor.AddDays(1);
        Assert.Equal(fresh.Id, Assert.Single(_store.ReviewRetention(through, 1, Token, floor)).Id);
        Assert.Equal([fresh.Id, newer.Id], _store.ReviewRetention(floor.AddDays(2), 3, Token, floor).Select(x => x.Id));
        Assert.Empty(_store.ReviewRetention(through.AddTicks(-1), token: Token, archivedAfter: floor));
        Sql($"UPDATE sessions SET updated={DateTimeOffset.UtcNow.UtcTicks} WHERE id=$id", fresh.Id);
        Assert.Empty(_store.ReviewRetention(through, token: Token, archivedAfter: floor));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.ReviewRetention(DateTimeOffset.UtcNow, 0, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.ReviewRetention(DateTimeOffset.UtcNow, 1001, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.ReviewRetention(DateTimeOffset.UtcNow.AddDays(1), token: Token));
        Assert.ThrowsAny<OperationCanceledException>(() => _store.ReviewRetention(DateTimeOffset.UtcNow, token: new(true)));
    }

    [Fact]
    public void A_delete_requires_an_issued_snapshot_its_owner_a_positive_activation_and_live_policy()
    {
        string id = Chat();
        var file = new ChatAttachment("image.png", "image/png", "cHJpdmF0ZQ==");
        _store.AppendBatch(id, [new("user", "naïve", Attachments: [file]), new("assistant", "résumé", Reasoning: "hidden")]);
        var item = Archive(id);
        Assert.Equal(2, item.MessageCount);
        long expected = Encoding.UTF8.GetByteCount("naïverésuméhidden" + JsonSerializer.Serialize(new[] { file }));
        Assert.Equal(expected, item.StoredBytes);
        using var other = new SessionStore(Database, "other");
        Assert.Empty(other.ReviewRetention(DateTimeOffset.UtcNow, token: Token));
        Assert.False(other.TryDeleteRetained(item, () => true, Token, Policy));
        Assert.False(_peer.TryDeleteRetained(item, () => true, Token, Policy));
        other.Dispose();
        _peer.Dispose();
        var forged = new RetentionCandidate(id, item.ArchivedAt, item.UpdatedAt, item.ArchiveGeneration, 2, expected);
        Assert.False(_store.TryDeleteRetained(forged, () => true, Token, Policy));
        var previewOnly = Assert.Single(_store.ReviewRetention(DateTimeOffset.UtcNow, token: Token));
        Assert.False(_store.TryDeleteRetained(previewOnly, () => true, Token, Policy));
        Assert.False(_store.TryDeleteRetained(item, () => false, Token, Policy));
        Assert.Throws<IOException>(() => _store.TryDeleteRetained(item, () => throw new IOException("approval unavailable"), Token, Policy));
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => _store.TryDeleteRetained(item, () =>
        {
            cancel.Cancel();
            return true;
        }, cancel.Token, Policy));
        Assert.Equal(2, _store.Messages(id).Count);
        Assert.True(_store.TryDeleteRetained(item, () => true, Token, Policy));
        Assert.Null(_store.Get(id));
        Assert.False(_store.TryDeleteRetained(item, () => throw new InvalidOperationException(), Token, Policy));
        Assert.Null(Sql("SELECT 1 FROM messages WHERE session_id=$id", id));
        Assert.Null(Sql("SELECT 1 FROM retention_origins WHERE session_id=$id", id));
    }

    [Theory]
    [InlineData("pin")]
    [InlineData("draft")]
    [InlineData("title")]
    [InlineData("route")]
    [InlineData("message")]
    [InlineData("archive")]
    public void A_change_and_undo_invalidates_the_exact_review_even_when_final_values_match(string change)
    {
        string id = Chat();
        _store.AppendBatch(id, [new("user", "input"), new("assistant", "reply")]);
        var initial = Archive(id);
        switch (change)
        {
            case "pin":
                _peer.Pin(id, true);
                _peer.Pin(id, false);
                break;
            case "draft":
                _peer.SaveDraft(id, "temporary");
                _peer.SaveDraft(id, "");
                break;
            case "title":
                _peer.Rename(id, "edited");
                _peer.Rename(id, "New chat");
                break;
            case "route":
                Sql("UPDATE session_routes SET destination='revised' WHERE session_id=$id", id);
                Sql("UPDATE session_routes SET destination='provider' WHERE session_id=$id", id);
                break;
            case "message":
                Sql("UPDATE messages SET content='other' WHERE session_id=$id AND role='assistant'", id);
                Sql("UPDATE messages SET content='reply' WHERE session_id=$id AND role='assistant'", id);
                break;
            case "archive":
                _peer.ArchiveInteractive(id, false);
                _peer.ArchiveInteractive(id, true);
                Sql($"UPDATE retention_origins SET archived_at={initial.ArchivedAt.UtcTicks} WHERE session_id=$id", id);
                Assert.True(Assert.Single(Review()).ArchiveGeneration > initial.ArchiveGeneration);
                break;
        }
        _peer.Dispose();
        Assert.False(_store.TryDeleteRetained(initial, () => throw new InvalidOperationException("stale policy call"), Token, Policy));
        Assert.True(_store.TryDeleteRetained(Assert.Single(Review()), () => true, Token, Policy));
    }
}
