using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed partial class PrivateSessionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesPrivateSessions-");
    private readonly SessionStore _store;
    private readonly SessionStore _peer;
    private readonly SessionRoute _route = new("provider", "origin");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public PrivateSessionTests()
    {
        _store = new SessionStore(Database, "work");
        _peer = new SessionStore(Database, "work");
    }

    public void Dispose()
    {
        _peer.Dispose();
        _store.Dispose();
        _root.Delete(true);
    }

    private void Sql(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private SessionInfo New(string? title = null, string? draft = null) =>
        _store.CreatePrivate(title, "/work", "model", _route, draft);

    private IReadOnlyList<ChatSelection> Browse(string query = "", int limit = 10, int offset = 0) =>
        _store.BrowsePrivate(query, limit, offset, null, Token);

    [Fact]
    public void ExplicitPlaceholderSurvivesFirstTurnAndRestartWithoutTakingOverAnUnnamedChat()
    {
        var blank = New();
        var named = New("New chat");
        var second = New();
        Assert.Throws<ArgumentException>(() => New(" NEW    chat "));
        Assert.Equal(named.Id, _peer.SelectPrivate("New CHAT", titleOnly: true).Id);
        using var reopened = new SessionStore(Database, "work");
        reopened.Rename(second.Id, "unrelated");
        foreach (var chat in new[] { blank, named })
            reopened.AppendBatch(chat.Id, [new("user", "question")], null, null, "suggested name");
        Assert.Equal("suggested name", _store.Get(blank.Id)!.Title);
        Assert.Equal("New chat", _store.Get(named.Id)!.Title);
        _peer.Delete(named.Id);
        reopened.Rename(second.Id, "New chat");
        reopened.AppendBatch(second.Id, [new("user", "hello")], null, null, "different");
        Assert.Equal("New chat", _store.Get(second.Id)!.Title);
    }

    [Fact]
    public void SuggestedNamesCannotShadowPrivateNamesOrExposeNamesFromTheOtherScope()
    {
        var named = New("design");
        var blank = New();
        _store.Create("Design #2", apiManaged: true);
        _store.AppendBatch(blank.Id, [new("user", "Design")], null, null, "Design");
        Assert.Equal("Design #2", _peer.Get(blank.Id)!.Title);
        Assert.Equal(named.Id, _peer.SelectPrivate("Design").Id);
        var remote = _store.Create(apiManaged: true);
        _store.AppendBatch(remote.Id, [new("user", "Design")], null, null, "Design");
        Assert.Equal("Design", _peer.Get(remote.Id)!.Title);
        Assert.Equal(named.Id, _peer.SelectPrivate("Design").Id);
        _store.AppendBatch(named.Id, [new("user", "follow-up")], null, null, "Should be ignored");
        Assert.Equal("design", _peer.Get(named.Id)!.Title);
    }

    [Fact]
    public async Task ConcurrentNamedOpenOrCreateReturnsOneBoundChatWithoutOverwritingDraftOrRoute()
    {
        using var start = new ManualResetEventSlim(false);
        Task<SessionInfo> Create(SessionStore store, string title, string owner) => Task.Run(() =>
        {
            start.Wait(Token);
            return store.CreatePrivate(title, owner, owner, new(owner, owner), owner, openExisting: true);
        }, Token);
        var a = Create(_store, "Résume\u0301", "one");
        var b = Create(_peer, "RÉSUMÉ", "two");
        start.Set();
        var chats = await Task.WhenAll(a, b);
        Assert.Equal(chats[0], chats[1]);
        var chat = Assert.Single(_store.List());
        Assert.Equal(chat.Model, chat.Workspace);
        Assert.Equal(chat.Draft, chat.Model);
        Assert.Equal(chat.Draft, _peer.Destination(chat.Id).Route!.Id);
        Assert.Throws<ArgumentException>(() => New("résumé"));
        _store.Archive(chat.Id, true);
        Assert.Throws<InvalidOperationException>(() => _peer.CreatePrivate("résumé", null, null, _route, openExisting: true));
        Assert.Throws<ArgumentException>(() => New("résumé"));
        Assert.Throws<KeyNotFoundException>(() => _peer.SelectPrivate("résumé"));
    }

    [Fact]
    public void FailureAtAnyPointRollsBackTitleDraftRouteAndPartialHistory()
    {
        var parent = New("old name", "my draft");
        _store.Append(parent.Id, new("user", "body"));
        var selected = _store.SelectPrivate(parent.Id);
        Sql("""
            CREATE TRIGGER reject_draft BEFORE UPDATE OF draft ON sessions BEGIN SELECT RAISE(ABORT,'no draft'); END;
            CREATE TRIGGER reject_name BEFORE UPDATE OF title ON sessions BEGIN SELECT RAISE(ABORT,'no title'); END;
            CREATE TRIGGER reject_copy BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT,'no copy'); END;
            """);
        Assert.Throws<SqliteException>(() => New("new name", "new draft"));
        Assert.Throws<SqliteException>(() => _store.RenamePrivate(selected, "new name"));
        Assert.Throws<SqliteException>(() => _store.BranchPrivate(selected, "new name"));
        var only = Assert.Single(_peer.List());
        Assert.Equal("old name", only.Title);
        Assert.Equal("my draft", only.Draft);
        Assert.Equal(_route, _peer.Destination(parent.Id).Route);
        Sql("DROP TRIGGER reject_draft; DROP TRIGGER reject_name; DROP TRIGGER reject_copy;");
        Assert.Equal("new name", _store.BranchPrivate(selected, "new name").Title);
    }

    [Theory]
    [InlineData("rename back")]
    [InlineData("restore")]
    [InlineData("change route")]
    [InlineData("model")]
    [InlineData("pin")]
    [InlineData("compact")]
    [InlineData("append")]
    [InlineData("delete")]
    [InlineData("replace")]
    public void SelectionSurvivesDraftOnlyAndCannotFollowAChangedChat(string action)
    {
        string id = New("test").Id;
        var turn = _store.Append(id, new("user", "body"));
        var pick = _store.SelectPrivate(id);
        _peer.SaveDraft(id, "peer edit");
        Assert.Equal("peer edit", _store.OpenPrivate(pick).Draft);
        Assert.Throws<InvalidOperationException>(() => _peer.OpenPrivate(pick));
        switch (action)
        {
            case "rename back": _peer.Rename(id, "other"); _peer.Rename(id, "test"); break;
            case "restore": _peer.Archive(id, true); _peer.Archive(id, false); break;
            case "change route": _peer.ChangeDestination(id, _route, "model", 1, new("other", "origin"), "model"); break;
            case "model": _peer.SetModel(id, "other"); break;
            case "pin": _peer.Pin(id, true); break;
            case "compact": _peer.Compact(id, turn.Sequence, new("user", "handoff")); break;
            case "append": _peer.Append(id, new("assistant", "new answer")); break;
            case "delete": _peer.Delete(id); break;
            case "replace": Sql("UPDATE messages SET content='other'"); break;
        }
        Assert.Throws<InvalidOperationException>(() => _store.OpenPrivate(pick));
        Assert.Throws<InvalidOperationException>(() => _store.RenamePrivate(pick, "unsafe"));
        Assert.Throws<InvalidOperationException>(() => _store.BranchPrivate(pick, "unsafe"));
        Assert.Empty(Browse("unsafe"));
    }

    [Fact]
    public void DeletedArchivedOrApiIdsNeverRedirectToAnIdenticallyNamedPrivateChat()
    {
        var original = New("owner");
        var byName = New(original.Id);
        Assert.Equal(original.Id, _store.SelectPrivate(original.Id).Id);
        _peer.Archive(original.Id, true);
        Assert.Throws<KeyNotFoundException>(() => _store.SelectPrivate(original.Id));
        _peer.Delete(original.Id);
        Assert.Throws<KeyNotFoundException>(() => _store.SelectPrivate(original.Id));
        Assert.Equal(byName.Id, _store.SelectPrivate(original.Id, titleOnly: true).Id);
        var remote = _peer.Create(apiManaged: true);
        var privateChat = New(remote.Id);
        Assert.Throws<KeyNotFoundException>(() => _store.SelectPrivate(remote.Id));
        Assert.Equal(privateChat.Id, _store.SelectPrivate(remote.Id, titleOnly: true).Id);
    }

    [Fact]
    public void PickerFiltersBeforePagingAndSearchesVisibleTextAcrossCompaction()
    {
        var first = New("first", "draft-needle");
        _store.Append(first.Id, new("system", "system-needle"));
        var user = _store.Append(first.Id, new("user", new string('a', 5000) + "Ωδ exact \"quotes\" café"));
        _store.Compact(first.Id, user.Sequence, new("user", "hidden-needle"));
        _store.Pin(first.Id, true);
        var second = New("second");
        _store.Append(second.Id, new("assistant", "other café"));
        var api = _store.Create("api", apiManaged: true);
        _store.Append(api.Id, new("user", "hidden café Ωδ"));
        using var other = new SessionStore(Database, "other");
        other.Create("hidden café Ωδ");
        var archived = New("hidden café Ωδ");
        _peer.Archive(archived.Id, true);
        Assert.Equal([second.Id, first.Id], Browse().Select(row => row.Id));
        Assert.Equal(second.Id, Assert.Single(Browse("CAFÉ", 1)).Id);
        Assert.Equal(first.Id, Assert.Single(Browse("café", 1, 1)).Id);
        Assert.Equal(first.Id, Assert.Single(Browse("ωΔ")).Id);
        Assert.Equal(first.Id, Assert.Single(Browse("\"quotes\"")).Id);
        Assert.Equal(first.Id, Assert.Single(Browse(first.Id[..16])).Id);
        Assert.Empty(Browse("needle"));
        Assert.Empty(Browse("hidden"));
        Assert.Throws<KeyNotFoundException>(() => _store.SelectPrivate(api.Id, exact: true));
        Assert.Throws<KeyNotFoundException>(() => _store.SelectPrivate("api"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Browse(limit: 101));
        Assert.Throws<ArgumentException>(() => Browse(new string('x', 257)));
        Assert.Throws<OperationCanceledException>(() => _store.BrowsePrivate("", 1, 0, null, new(true)));
    }
}
