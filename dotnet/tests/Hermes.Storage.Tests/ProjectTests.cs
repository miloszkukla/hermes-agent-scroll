using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class ProjectTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesProjects-");
    private string Database => Path.Combine(_root.FullName, "conversations.db");
    private string First => Path.Combine(_root.FullName, "code");
    private string Second => Path.Combine(_root.FullName, "docs");
    private string Third => Path.Combine(_root.FullName, "workshop");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void NamedProjectsAndLabelsSurviveARestartWithoutCreatingOrModifyingFolders()
    {
        ProjectInfo created;
        using (var store = new SessionStore(Database))
        {
            created = store.CreateProject("   New / Project 📦   ",
                [new(First, "Source"), new(Second, "Design", true), new(Path.Combine(First, "."))],
                " Project plan\nSecond line ");
            Assert.Equal("New / Project 📦", created.Name);
            Assert.Equal("new-project", created.Slug);
            Assert.Equal("Project plan\nSecond line", created.Description);
            Assert.Equal(Second, created.PrimaryPath);
            Assert.Equal([new(Second, "Design", true), new(First, "Source")], created.Folders);
            Assert.False(Directory.Exists(First));
        }
        using var reopened = new SessionStore(Database);
        var project = Assert.Single(reopened.ListProjects());
        Assert.Equal(created.Id, project.Id);
        Assert.Equal(created.CreatedAt, project.CreatedAt);
        Assert.Equal(created.Folders, project.Folders);
        var changed = reopened.UpdateProject("NEW-PROJECT", name: "Revised");
        Assert.Equal(created.Slug, changed.Slug);
        Assert.Equal(created.Description, changed.Description);
        Assert.Equal("Revised", reopened.GetProject(created.Id)!.Name);
        Assert.Equal("", reopened.UpdateProject(created.Id, description: "").Description);
        Assert.Equal("Reference", reopened.UpdateProjectFolderLabel(created.Slug, Second, "Reference").Folders[0].Label);
        Assert.Null(reopened.UpdateProjectFolderLabel(created.Id, Second, null).Folders[0].Label);
        Assert.False(Directory.Exists(Second));
        Assert.Empty(reopened.List());
    }

    [Fact]
    public void EmptyProjectPromotesFirstAddedThenOldestRemainingFolder()
    {
        using var store = new SessionStore(Database);
        var project = store.CreateProject("Notebook");
        Assert.Null(project.PrimaryPath);
        Assert.Empty(project.Folders);
        Assert.Empty(store.BrowseProject(project.Id));
        Assert.Equal(First, store.AddProjectFolder(project.Id, First, "Main").PrimaryPath);
        Assert.Equal(First, store.AddProjectFolder(project.Id, Second, "Reference").PrimaryPath);
        Assert.Equal(Third, store.AddProjectFolder(project.Id, Third, primary: true).PrimaryPath);
        var relabeled = store.AddProjectFolder(project.Id, Second + Path.DirectorySeparatorChar, "Guide");
        Assert.Equal(3, relabeled.Folders.Count);
        Assert.Equal("Guide", relabeled.Folders.Single(f => f.Path == Second).Label);
        Assert.Equal(Second, store.SetPrimaryFolder(project.Id, Second).PrimaryPath);
        Assert.Equal(First, store.RemoveProjectFolder(project.Id, Second).PrimaryPath);
        Assert.Equal(Third, store.RemoveProjectFolder(project.Id, First).PrimaryPath);
        Assert.Null(store.RemoveProjectFolder(project.Id, Third).PrimaryPath);
        Assert.Throws<KeyNotFoundException>(() => store.SetPrimaryFolder(project.Id, Third));
        Assert.Throws<KeyNotFoundException>(() => store.RemoveProjectFolder(project.Id, Third));
        Assert.Throws<KeyNotFoundException>(() => store.UpdateProjectFolderLabel(project.Id, Third, "not a member"));
    }

    [Fact]
    public void NameCollisionsAreNumberedAndSelectorsAreStableAcrossArchives()
    {
        using var store = new SessionStore(Database);
        var first = store.CreateProject("Test Project");
        store.ArchiveProject(first.Id, true);
        Assert.Empty(store.ListProjects());
        Assert.True(Assert.Single(store.ListProjects(true)).Archived);
        Assert.True(store.GetProject(first.Slug)!.Archived);
        Assert.Equal("test-project-2", store.CreateProject("Test Project").Slug);
        Assert.Equal("test-project-3", store.CreateProject("Other", slug: "TEST-PROJECT").Slug);
        Assert.Equal("custom_2", store.CreateProject("Foo", slug: " Custom_2 ").Slug);
        Assert.Equal("project", store.CreateProject("資料").Slug);
        var longName = new string('a', 80);
        Assert.Equal(64, store.CreateProject(longName).Slug.Length);
        Assert.Equal(new string('a', 62) + "-2", store.CreateProject(longName).Slug);
        Assert.False(store.ArchiveProject(first.Slug, false).Archived);
        Assert.Equal(first.Id, store.ListProjects()[0].Id);
    }

    [Fact]
    public void FolderAncestryIsLexicalAndNestedOwnersAreMostSpecific()
    {
        using var store = new SessionStore(Database);
        string sub = Path.Combine(First, "api");
        string nested = Path.Combine(sub, "src");
        var parent = store.CreateProject("Parent", [new(First), new(Second)]);
        var child = store.CreateProject("API", [new(sub)]);
        Assert.Equal(child.Id, store.ProjectForPath(nested)!.Id);
        Assert.Equal(parent.Id, store.ProjectForPath(sub + ".backup")!.Id);
        Assert.Equal(parent.Id, store.ProjectForPath(Path.Combine(Second, "section"))!.Id);
        Assert.Null(store.ProjectForPath(First + "-other"));
        Assert.Null(store.ProjectForPath(Path.Combine(First, "..", "outside")));
        Assert.Null(store.ProjectForPath("api"));
        Assert.Null(store.ProjectForPath(""));
        if (OperatingSystem.IsWindows()) Assert.Equal(parent.Id, store.ProjectForPath(First.ToUpperInvariant())!.Id);
        else Assert.Null(store.ProjectForPath(First.ToUpperInvariant()));
        store.ArchiveProject(child.Id, true);
        Assert.Equal(parent.Id, store.ProjectForPath(nested)!.Id);
        Assert.Equal(child.Id, store.ProjectForPath(nested, includeArchived: true)!.Id);
    }

    [Fact]
    public void BrowsingFiltersMembersBeforeRankingAndLeavesWorkspaceQueriesAlone()
    {
        using var store = new SessionStore(Database);
        string nested = Path.Combine(First, "api");
        string literal = Path.Combine(_root.FullName, "notes_50% O'Brien");
        var project = store.CreateProject("Tools", [new(First), new(nested), new(Second), new(literal)]);
        var primary = store.Create("source", First);
        var within = store.Create("API", nested);
        var docs = store.Create("needle", Second);
        var matching = store.Create("needle", Path.Combine(literal, "inside"));
        var archived = store.Create("needle", First);
        var loose = store.Create("no folder");
        store.Create("unrelated", "relative");
        store.Create("needle", First + "-sibling");
        store.Create("needle", Path.Combine(_root.FullName, "notesx50percent O'Brien"));
        store.Create("needle", Path.Combine(First, "..", "escape"));
        store.Append(primary.Id, new("system", "hidden token"));
        store.Append(within.Id, new("user", "needle"));
        store.Append(within.Id, new("assistant", "needle again"));
        store.Append(store.Create("needle", Third).Id, new("user", "newest unrelated needle"));
        store.Pin(primary.Id, true);
        store.Archive(archived.Id, true);
        Assert.Equal(primary.Id, Assert.Single(store.BrowseProject(project.Slug, limit: 1)).Id);
        Assert.Equal(4, store.BrowseProject(project.Id).Count);
        var expected = new[] { within.Id, docs.Id, matching.Id }.Order().ToArray();
        foreach (string term in new[] { "needle", "NE", "  needLE  " })
        {
            var hits = store.BrowseProject(project.Id, term, limit: 3);
            Assert.Equal(expected, hits.Select(row => row.Id).Order());
            Assert.Equal("needle again", hits.Single(s => s.Id == within.Id).Snippet);
        }
        Assert.Equal(archived.Id, Assert.Single(store.BrowseProject(project.Id, "needle", archived: true)).Id);
        Assert.Empty(store.BrowseProject(project.Id, "hidden token"));
        Assert.Equal(primary.Id, Assert.Single(store.Browse(workspace: First)).Id);
        Assert.Equal(loose.Id, Assert.Single(store.Browse(workspace: "")).Id);
        Assert.Equal(1, store.Projects().Single(p => p.Workspace == First).Count);
        store.ArchiveProject(project.Id, true);
        Assert.Equal(4, store.BrowseProject(project.Id).Count);
        Assert.Single(store.List(archived: true));
    }

    [Fact]
    public void AnotherProfileCannotReadOrModifyProjectsEvenWhenTheDatabaseIsShared()
    {
        using var alice = new SessionStore(Database, "alice");
        using var bob = new SessionStore(Database, "bob");
        var project = alice.CreateProject("Shared label", [new(First, "private")]);
        var first = alice.Create("Alice", First);
        Assert.Null(bob.GetProject(project.Id));
        Assert.Null(bob.GetProject(project.Slug));
        Assert.Null(bob.ProjectForPath(First));
        Assert.Empty(bob.ListProjects(true));
        Assert.Throws<KeyNotFoundException>(() => bob.ArchiveProject(project.Id, true));
        Assert.Throws<KeyNotFoundException>(() => bob.AddProjectFolder(project.Id, Second));
        Assert.Throws<KeyNotFoundException>(() => bob.UpdateProject(project.Id, "changed"));
        Assert.Throws<KeyNotFoundException>(() => bob.BrowseProject(project.Id));
        var independent = bob.CreateProject("Shared label", [new(First)]);
        var second = bob.Create("Bob", First);
        Assert.Equal(project.Slug, independent.Slug);
        Assert.Equal(first.Id, Assert.Single(alice.BrowseProject(project.Slug)).Id);
        Assert.Equal(second.Id, Assert.Single(bob.BrowseProject(project.Slug)).Id);
        Assert.Null(bob.GetProject(independent.Slug)!.Folders[0].Label);
        Assert.False(alice.GetProject(project.Id)!.Archived);
    }

    [Fact]
    public void ConflictingPrimaryPathsRollbackTheEntireEditAndRestoreSafely()
    {
        using var store = new SessionStore(Database);
        var first = store.CreateProject("A", [new(First)]);
        Assert.Throws<InvalidOperationException>(() => store.CreateProject("B", [new(Path.Combine(First, "."))]));
        Assert.Single(store.ListProjects());
        var other = store.CreateProject("B", [new(Second)]);
        Assert.Equal("b", other.Slug);
        Assert.Throws<InvalidOperationException>(() => store.AddProjectFolder(other.Id, First, "new", primary: true));
        Assert.Single(store.GetProject(other.Id)!.Folders);
        store.AddProjectFolder(other.Id, First);
        Assert.Throws<InvalidOperationException>(() => store.RemoveProjectFolder(other.Id, Second));
        Assert.Equal(Second, store.GetProject(other.Id)!.PrimaryPath);
        store.ArchiveProject(first.Id, true);
        store.SetPrimaryFolder(other.Id, First);
        Assert.Throws<InvalidOperationException>(() => store.ArchiveProject(first.Id, false));
        Assert.True(store.GetProject(first.Id)!.Archived);
        store.SetPrimaryFolder(other.Id, Second);
        Assert.False(store.ArchiveProject(first.Id, false).Archived);
    }

    [Fact]
    public async Task CompetingClientsCannotCreateTwoActivePrimariesOrLoseEachOthersChanges()
    {
        using var left = new SessionStore(Database);
        using var right = new SessionStore(Database);
        var token = TestContext.Current.CancellationToken;
        using var start = new ManualResetEventSlim();
        Task<ProjectInfo?> Create(SessionStore store) => Task.Run<ProjectInfo?>(() =>
        {
            start.Wait(token);
            try { return store.CreateProject("Team", [new(First)]); }
            catch (InvalidOperationException) { return null; }
        }, token);
        var first = Create(left);
        var second = Create(right);
        start.Set();
        var attempts = await Task.WhenAll(first, second);
        var project = Assert.Single(attempts.OfType<ProjectInfo>());
        Assert.Single(left.ListProjects());
        await Task.WhenAll(
            Task.Run(() => left.AddProjectFolder(project.Id, Second), token),
            Task.Run(() => right.AddProjectFolder(project.Id, Third), token));
        var updated = Assert.Single(right.ListProjects());
        Assert.Equal(First, updated.PrimaryPath);
        Assert.Single(updated.Folders, f => f.IsPrimary);
        Assert.Equal(new[] { First, Second, Third }.Order(), updated.Folders.Select(f => f.Path).Order());
    }

    [Fact]
    public void AFilesystemRootMatchesItsDescendantsAndSkipsMissingOrInvalidWorkspaceValues()
    {
        using var store = new SessionStore(Database);
        var root = Path.GetPathRoot(First)!;
        var project = store.CreateProject("Drive", [new(root)]);
        Assert.Equal(root, project.PrimaryPath);
        Assert.Equal(project.Id, store.ProjectForPath(First)!.Id);
        var target = store.Create("Real", First);
        store.Create("No path");
        store.Create("Empty", "");
        store.Create("Invalid", First + "\0");
        Assert.Equal(target.Id, Assert.Single(store.BrowseProject(project.Id)).Id);
    }

    [Fact]
    public void InvalidInputCannotLeavePartialProjectsOrEraseExistingNames()
    {
        using var store = new SessionStore(Database);
        Assert.Throws<ArgumentException>(() => store.CreateProject("  "));
        Assert.Throws<ArgumentException>(() => store.CreateProject("A", [new("relative")]));
        Assert.Throws<ArgumentException>(() => store.CreateProject("A", [new(First, null, true), new(Second, null, true)]));
        Assert.Throws<ArgumentException>(() => store.CreateProject("A", slug: "../outside"));
        Assert.Throws<ArgumentException>(() => store.CreateProject("A", slug: "_leading"));
        Assert.Throws<ArgumentException>(() => store.CreateProject("A", slug: new string('x', 65)));
        Assert.Throws<ArgumentException>(() => store.CreateProject("A", description: new string('x', 8193)));
        Assert.Empty(store.ListProjects());
        var project = store.CreateProject("Initial", [new(First)]);
        Assert.Throws<ArgumentException>(() => store.UpdateProject(project.Id, " \n "));
        Assert.Equal("Initial", store.GetProject(project.Id)!.Name);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.BrowseProject(project.Id, limit: -1));
    }

    [Fact]
    public void AdditiveUpgradeAndFolderEditsPreserveQueuedInputsDraftsAndWorkspaceClaims()
    {
        SessionInfo session;
        string inputId;
        ChatAttachment file = new("note", "text/plain", "aGk=");
        using (var store = new SessionStore(Database))
        {
            session = store.Create("Pending", First, "demo");
            inputId = store.EnqueueInput(session.Id, "pending question", [file]).Id;
            store.SaveDraft(session.Id, "draft");
        }
        using (var legacy = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Database, Pooling = false, ForeignKeys = false
        }.ToString()))
        {
            legacy.Open();
            using var command = legacy.CreateCommand();
            command.CommandText = "DROP TABLE project_folders; DROP TABLE named_projects;";
            command.ExecuteNonQuery();
        }
        using var upgraded = new SessionStore(Database);
        var project = upgraded.CreateProject("Workbench", [new(First), new(Second)]);
        Assert.Empty(upgraded.BrowseProject(project.Id, "pending question"));
        upgraded.SetPrimaryFolder(project.Id, Second);
        upgraded.RemoveProjectFolder(project.Id, First);
        upgraded.ArchiveProject(project.Id, true);
        Assert.Empty(upgraded.BrowseProject(project.Id));
        var saved = upgraded.Get(session.Id)!;
        Assert.Equal(session.Workspace, saved.Workspace);
        Assert.Equal("draft", saved.Draft);
        var message = upgraded.QueuedMessage(session.Id, inputId);
        Assert.Equal(file, Assert.Single(message.Attachments!));
        upgraded.AppendBatch(session.Id, [message], new QueueClaim(inputId, session.Model, session.Workspace));
        Assert.Empty(upgraded.QueuedInputs(session.Id));
        Assert.Equal(message.Content, Assert.Single(upgraded.Messages(session.Id)).Content);
    }
}
