using Microsoft.Data.Sqlite;

namespace Hermes.Board.Tests;

public sealed class BoardStoreTests : BoardFixture
{
    [Fact]
    public void IndependentHandlesShareAProfileAndKeepOtherProfilesSeparate()
    {
        var card = Board.Create("  Draft copy  ", "The brief", "writer", 8, tenant: "release");
        var second = new BoardStore(Home);
        Assert.Equal(card, second.Get(card.Id));
        Assert.Equal("Draft copy", card.Title);
        Assert.Equal("ready", card.Status);
        Assert.Equal("release", card.Tenant);
        Assert.Equal(8, card.Priority);
        Assert.True(File.Exists(Board.DatabasePath));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Board.DatabasePath));
        var another = new BoardStore(Path.Join(Path.GetDirectoryName(Home), "other"));
        Assert.Empty(another.List());
        Assert.Throws<KeyNotFoundException>(() => another.Get(card.Id));
    }

    [Fact]
    public void CardFiltersPaginationAndOrderingAreStable()
    {
        var first = Board.Create("first", assignee: "writer", priority: 2, tenant: "A");
        var second = Board.Create("second", assignee: "review", priority: 9, tenant: "A");
        var third = Board.Create("third", assignee: "writer", priority: 2, tenant: "B");
        var fourth = Board.Create("fourth", assignee: "writer", priority: 100, tenant: "A");
        Board.Transition(fourth.Id, "archived");
        Assert.Equal([second.Id, first.Id, third.Id], Board.List().Select(c => c.Id));
        Assert.Equal(first.Id, Assert.Single(Board.List(limit: 1, offset: 1)).Id);
        Assert.Equal(first.Id, Assert.Single(Board.List("ready", "writer", "A")).Id);
        Assert.Equal(fourth.Id, Assert.Single(Board.List(status: "archived")).Id);
        Assert.Equal(fourth.Id, Board.List(includeArchived: true)[0].Id);
        Assert.Empty(Board.List(assignee: "writer' OR 1 = 1"));
        Assert.Throws<ArgumentException>(() => Board.List("unknown"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Board.List(limit: 201));
    }

    [Fact]
    public void CommentsAssignmentsAndMetadataUpdatesRemainInEventOrder()
    {
        var created = Board.Create("Initial", "Before");
        var updated = Board.Update(created.Id, title: "Revised", body: "After", priority: 3);
        Assert.Equal("Revised", updated.Title);
        Assert.Equal("After", updated.Body);
        Assert.Equal(3, updated.Priority);
        Board.Assign(created.Id, "research");
        var note = Board.Comment(created.Id, "One 'quoted' line\nand another.");
        var response = Board.Comment(created.Id, "Acknowledged", "research");
        var detail = new BoardStore(Home).Details(created.Id);
        Assert.Equal("research", detail.Task.Assignee);
        Assert.Equal("user", note.Author);
        Assert.Equal([note, response], detail.Comments);
        Assert.Equal(["created", "updated", "assigned", "commented", "commented"], detail.Events.Select(e => e.Kind));
        Assert.Null(Board.Assign(created.Id, null).Assignee);
        Assert.Throws<ArgumentException>(() => Board.Comment(created.Id, " "));
        Assert.Throws<ArgumentException>(() => Board.Create("hidden\u202E"));
        Assert.Throws<KeyNotFoundException>(() => Board.Comment("missing", "no task here"));
    }

    [Fact]
    public void ExistingNonBoardDatabaseIsRefusedWithoutModifyingIt()
    {
        Directory.CreateDirectory(Home);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Board.DatabasePath, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE incoming(id INTEGER PRIMARY KEY); INSERT INTO incoming VALUES(1);";
            command.ExecuteNonQuery();
        }
        var original = File.ReadAllBytes(Board.DatabasePath);
        Assert.Throws<InvalidDataException>(() => Board.Create("No change"));
        Assert.Equal(original, File.ReadAllBytes(Board.DatabasePath));
    }

    [Fact]
    public void RefusesSymbolicLinkToAnotherBoard()
    {
        if (OperatingSystem.IsWindows()) return;
        var card = Board.Create("Only here");
        var alias = new BoardStore(Path.Combine(Path.GetDirectoryName(Home)!, "alias"));
        Directory.CreateDirectory(Path.GetDirectoryName(alias.DatabasePath)!);
        File.CreateSymbolicLink(alias.DatabasePath, Board.DatabasePath);
        Assert.Throws<UnauthorizedAccessException>(() => alias.Get(card.Id));
    }

    [Fact]
    public async Task ConcurrentDuplicateCreatesProduceOneTaskAndOneCreationEvent()
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(
            () => new BoardStore(Home).Create("Retry " + i, idempotencyKey: "import-7").Id, Token)));
        var id = Assert.Single(ids.Distinct());
        Assert.Single(Board.List());
        Assert.Single(Board.Details(id).Events);
        Board.Transition(id, "archived");
        var replacement = Board.Create("Replacement", idempotencyKey: "import-7");
        Assert.NotEqual(id, replacement.Id);
        Assert.Throws<InvalidOperationException>(() => Board.Transition(id, "ready"));
        Assert.Equal("archived", Board.Get(id).Status);
    }
}
