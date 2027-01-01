namespace Hermes.Storage.Tests;

public sealed class SessionBrowserTests
{
    [Fact]
    public void FiltersAreAppliedBeforeRankingConversations()
    {
        using var db = new SessionStore(":memory:");
        var first = db.Create("A quoted \"term\"", "/one");
        var second = db.Create("Another", "/one");
        var other = db.Create("term", "/two");
        var archived = db.Create("term", "/one");
        var loose = db.Create("Personal");
        db.Append(first.Id, new("system", "private"));
        db.Append(second.Id, new("user", "Find term"));
        db.Append(second.Id, new("assistant", "Found term twice"));
        db.Pin(first.Id, true);
        db.Archive(archived.Id, true);
        Assert.Equal(2, db.Projects().Single(p => p.Workspace == "/one").Count);
        Assert.Equal(1, Assert.Single(db.Projects(archived: true)).Count);
        Assert.Equal(loose.Id, Assert.Single(db.Browse(workspace: "")).Id);
        Assert.Equal(other.Id, Assert.Single(db.Browse("term", "/two")).Id);
        Assert.Equal(first.Id, Assert.Single(db.Browse(workspace: "/one", limit: 1)).Id);
        Assert.Equal(first.Id, Assert.Single(db.Browse("\"term\"")).Id);
        Assert.Equal(archived.Id, Assert.Single(db.Browse("term", "/one", archived: true)).Id);
        Assert.Empty(db.Browse("private"));
        Assert.Equal(2, db.Browse("te", "/one").Count);
        var hits = db.Browse("term", "/one", limit: 2);
        Assert.Equal(2, hits.Count);
        Assert.Equal("Found term twice", hits.Single(r => r.Id == second.Id).Snippet);
    }
}
