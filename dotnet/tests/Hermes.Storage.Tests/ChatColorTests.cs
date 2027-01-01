using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class ChatColorTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("HermesChatColors-");
    private string Database => Path.Combine(_home.FullName, "conversations.db");
    private string Folder => Path.Combine(_home.FullName, "src");
    private string Nested => Path.Combine(Folder, "sub");
    private SessionStore Open(string profile = "work") => new(Database, profile);
    public void Dispose() => _home.Delete(true);

    [Fact]
    public void MostSpecificActiveProjectWinsIncludingWhenItHasNoColor()
    {
        using var store = Open();
        var root = store.CreateProject("Root", [new(Folder)]);
        var nested = store.CreateProject("Nested", [new(Nested)]);
        var leaf = store.Create("Leaf", Path.Combine(Nested, "further")).Id;
        var plain = store.Create("Not nested", Nested + "-other").Id;
        var adjacent = store.Create("Neighbor", Folder + "-other").Id;
        var loose = store.Create("Loose").Id;
        store.SetColor(store.ProjectColors()[root.Id], ChatColor.Green);
        var colors = store.ChatColors([leaf, plain, adjacent, loose, leaf]);
        Assert.Equal(4, colors.Count);
        Assert.Null(colors[leaf].Effective);
        Assert.Equal(ChatColor.Green, colors[plain].Inherited);
        Assert.Null(colors[adjacent].Inherited);
        Assert.Null(colors[loose].Effective);
        store.SetColor(store.ProjectColors()[nested.Id], ChatColor.Azure);
        Assert.Equal(ChatColor.Azure, store.ChatColors([leaf])[leaf].Effective);
        store.SetColor(store.ChatColors([leaf])[leaf], ChatColor.Orange);
        var copy = store.Branch(leaf);
        Assert.Equal(ChatColor.Azure, store.ChatColors([copy.Id])[copy.Id].Effective);
        store.ArchiveProject(nested.Id, true);
        Assert.Equal(ChatColor.Orange, store.ChatColors([leaf])[leaf].Effective);
        store.SetColor(store.ChatColors([leaf])[leaf], null);
        Assert.Equal(ChatColor.Green, store.ChatColors([leaf])[leaf].Effective);
        store.ArchiveProject(nested.Id, false);
        Assert.Equal(ChatColor.Azure, store.ChatColors([leaf])[leaf].Effective);
        store.SetColor(store.ProjectColors()[nested.Id], null);
        Assert.Null(store.ChatColors([leaf])[leaf].Effective);
        store.RemoveProjectFolder(nested.Id, Nested);
        Assert.Equal(ChatColor.Green, store.ChatColors([leaf])[leaf].Effective);
    }

    [Fact]
    public void ColorsDoNotAlterTranscriptsOrderingOrReadAndDraftStateAndSurviveArchiveAndReopen()
    {
        string id;
        using (var store = Open())
        {
            id = store.Create("A", Folder, "model").Id;
            store.Pin(id, true);
            store.SaveDraft(id, "private draft");
            var answer = store.Append(id, new("assistant", "a private answer"));
            store.Pin(store.Create("B", Nested).Id, true);
            var original = store.Get(id);
            var before = store.Browse();
            foreach (var color in Enum.GetValues<ChatColor>())
            {
                store.SetColor(store.ChatColors([id])[id], color);
                Assert.Equal(color, store.ChatColors([id])[id].Effective);
            }
            Assert.Equal(original, store.Get(id));
            Assert.Equal(before, store.Browse());
            Assert.Equal(answer.Sequence, store.UnreadCompletion(id));
            store.Archive(id, true);
        }
        using var reopened = Open();
        var archived = reopened.ChatColors([id])[id];
        Assert.True(archived.Archived);
        Assert.Equal(ChatColor.Rose, archived.Choice);
        reopened.SetColor(archived, ChatColor.Mint);
        reopened.Archive(id, false);
        reopened.Rename(id, "New name");
        Assert.Equal(ChatColor.Mint, reopened.ChatColors([id])[id].Effective);
        reopened.Delete(id);
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT count(*) FROM session_colors";
        Assert.Equal(0L, query.ExecuteScalar());
        query.CommandText = "SELECT name FROM pragma_table_info('session_colors') ORDER BY cid";
        using var reader = query.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        Assert.Equal(["session_id", "swatch", "revision"], names);
    }

    [Fact]
    public void NeverExposesAnotherProfileOrAnApiChatEvenWhenSharingAWorkspace()
    {
        using var first = Open();
        using var second = Open("second");
        var a = first.Create("Chat", Folder).Id;
        var shared = first.Create("Chat", Folder, apiManaged: true).Id;
        var b = second.Create("Chat", Folder).Id;
        var project = first.CreateProject("Same", [new(Folder)]);
        second.CreateProject("Same", [new(Folder)]);
        first.SetColor(first.ProjectColors()[project.Id], ChatColor.Yellow);
        var only = Assert.Single(first.ChatColors([a, b, shared, "missing"]));
        Assert.Equal(a, only.Key);
        Assert.Equal(ChatColor.Yellow, only.Value.Inherited);
        Assert.Throws<InvalidOperationException>(() => second.SetColor(only.Value, ChatColor.Blue));
        Assert.Throws<ArgumentOutOfRangeException>(() => first.SetColor(only.Value, (ChatColor)12));
        Assert.DoesNotContain(project.Id, second.ProjectColors().Keys);
        Assert.Null(Assert.Single(second.ChatColors([a, b, shared])).Value.Effective);
    }

    [Fact]
    public void StaleDialogsCannotOverwriteAnotherWindowEvenAfterClearOrInheritanceChanges()
    {
        using var window = Open();
        using var peer = Open();
        string id = window.Create("Chat", Folder).Id;
        string project = window.CreateProject("One", [new(Folder)]).Id;
        ColorReview Read() => window.ChatColors([id])[id];
        void Stale(ColorReview review) =>
            Assert.Throws<InvalidOperationException>(() => window.SetColor(review, ChatColor.Blue));
        var old = Read();
        var oldProject = window.ProjectColors()[project];
        peer.SetColor(peer.ProjectColors()[project], ChatColor.Orange);
        Stale(old);
        Stale(oldProject);
        old = Read();
        peer.SetColor(peer.ChatColors([id])[id], ChatColor.Violet);
        peer.SetColor(peer.ChatColors([id])[id], null);
        Stale(old);
        old = Read();
        peer.SetWorkspace(id, Nested);
        Stale(old);
        old = Read();
        peer.Archive(id, true);
        Stale(old);
        old = Read();
        peer.Delete(id);
        Stale(old);
    }
}
