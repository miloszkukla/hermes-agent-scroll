using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class ProjectCommandTests
{
    private static string Folder(CliFixture f, string name) =>
        Directory.CreateDirectory(Path.Combine(f.Root, name)).FullName;

    [Fact]
    public async Task ProjectsHaveStableSlugsMultipleMembersEditableMetadataAndReversibleArchives()
    {
        using var f = new CliFixture();
        string first = Folder(f, "Client application"), second = Folder(f, "API"), third = Folder(f, "Docs");
        var created = await f.Ok("project", "create", "Release work", first, "--primary", second,
            "--slug", "release", "--description", "Coordinates two folders.", "--json");
        var id = created.Json.GetProperty("id").GetString()!;
        Assert.Equal("release", created.Json.GetProperty("slug").GetString());
        Assert.Equal(second, created.Json.GetProperty("primaryPath").GetString());
        Assert.Equal(2, created.Json.GetProperty("folders").GetArrayLength());
        Assert.Equal(f.Workspace, f.Profile.Load().Workspace);
        Assert.Equal(id, Assert.Single((await f.Ok("projects", "ls", "--json")).Json.EnumerateArray()).GetProperty("id").GetString());
        var renamed = await f.Ok("project", "rename", id, "Release checklist", "--json");
        Assert.Equal("release", renamed.Json.GetProperty("slug").GetString());
        Assert.Equal("Release checklist", renamed.Json.GetProperty("name").GetString());
        await f.Ok("project", "edit", "release", "--description", "Includes the docs.");
        var added = await f.Ok("project", "add-folder", id, third, "--label", "manual", "--primary", "--json");
        Assert.Equal(third, added.Json.GetProperty("primaryPath").GetString());
        Assert.Equal(3, added.Json.GetProperty("folders").GetArrayLength());
        Assert.Contains("manual", (await f.Ok("project", "show", "release")).Out);
        await f.Ok("project", "label", id, third, "--label", "guide");
        Assert.Contains("guide", (await f.Ok("project", "show", "release")).Out);
        await f.Ok("project", "label", "release", third);
        await f.Ok("project", "set-primary", id, first);
        var details = await f.Ok("project", "show", "release", "--json");
        Assert.Equal(first, details.Json.GetProperty("primaryPath").GetString());
        Assert.Equal("Includes the docs.", details.Json.GetProperty("description").GetString());
        Assert.DoesNotContain("guide", details.Out);
        Assert.Equal(0, (await f.Ok("-p", "other", "project", "list", "--json")).Json.GetArrayLength());

        await f.Ok("project", "archive", id);
        Assert.Empty((await f.Ok("project", "list", "--json")).Json.EnumerateArray());
        var all = await f.Ok("projects", "list", "--all", "--json");
        Assert.True(Assert.Single(all.Json.EnumerateArray()).GetProperty("archived").GetBoolean());
        Assert.Equal(2, (await f.Run("chat", "--project", id, "-z", "not sent")).Code);
        await f.Ok("project", "restore", "release");
        await f.Ok("project", "remove-folder", "release", third);
        Assert.True(Directory.Exists(third));
        Assert.DoesNotContain(third, (await f.Ok("project", "show", "release")).Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task OnlyExplicitUseChangesTheProfileWorkspace()
    {
        using var f = new CliFixture();
        string first = Folder(f, "first"), second = Folder(f, "second");
        await f.Ok("project", "create", "Demo", first, "--use");
        Assert.Equal(first, f.Profile.Load().Workspace);
        await f.Ok("project", "add-folder", "demo", second, "--label", "service");
        await f.Ok("project", "use", "demo", "--label", "service");
        Assert.Equal(second, f.Profile.Load().Workspace);
        Assert.Equal("stored-model", f.Profile.Load().Model);
        Assert.Equal("profile-private", f.Profile.Load().Instructions);

        var temporary = await f.Ok("project", "chat", "demo", "--model", "alternate", "-z", "First", "--json");
        var selected = await f.Ok("chat", "--project", "demo", "--folder", second, "-z", "Second", "--json");
        var byLabel = await f.Ok("--project", "demo", "--label", "service", "-z", "Third", "--json");
        var normal = await f.Ok("-z", "Fourth", "--json");
        var direct = await f.Ok("--workspace", f.Workspace, "-z", "Fifth", "--json");
        string SessionId(CliResult row) => row.Json.GetProperty("session_id").GetString()!;
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        string? SelectedWorkspace(CliResult row) => store.Get(SessionId(row))!.Workspace;
        Assert.Equal(first, SelectedWorkspace(temporary));
        Assert.Equal(second, SelectedWorkspace(selected));
        Assert.Equal(second, SelectedWorkspace(byLabel));
        Assert.Equal(second, SelectedWorkspace(normal));
        Assert.Equal(f.Workspace, SelectedWorkspace(direct));
        Assert.Equal(["alternate", "stored-model", "stored-model", "stored-model", "stored-model"], f.Requests.Select(r => r.Options.Model));
        Assert.Equal(2, (await f.Run("-r", SessionId(temporary), "--project", "demo", "--folder", second, "-z", "Wrong")).Code);
        Assert.Equal(5, f.Requests.Count);
        await f.Ok("project", "archive", "demo");
        Assert.Equal(second, f.Profile.Load().Workspace);
        await f.Ok("project", "restore", "demo");
        await f.Ok("project", "remove-folder", "demo", second);
        Assert.Equal(second, f.Profile.Load().Workspace);
        await f.Ok("project", "use");
        Assert.Null(f.Profile.Load().Workspace);
    }

    [Fact]
    public async Task NestedConversationsAreGroupedWithoutWideningSelectableFolders()
    {
        using var f = new CliFixture();
        string first = Folder(f, "app"), nested = Folder(f, Path.Combine("app", "tests"));
        string sibling = Folder(f, "app-backup");
        await f.Ok("project", "create", "Release", first);
        await f.Ok("sessions", "new", "Root conversation", "--project", "release");
        await f.Ok("sessions", "new", "Nested conversation", "--workspace", nested);
        await f.Ok("sessions", "new", "Other folder", "--workspace", sibling);
        var found = await f.Ok("project", "sessions", "release", "--json");
        Assert.Equal(["Nested conversation", "Root conversation"], found.Json.EnumerateArray()
            .Select(row => row.GetProperty("title").GetString()).Order());
        Assert.Single((await f.Ok("project", "sessions", "release", "nested", "--json")).Json.EnumerateArray());
        Assert.Equal(2, (await f.Run("project", "chat", "release", "--folder", nested, "-z", "No")).Code);
        Assert.Equal(2, (await f.Run("project", "use", "release", "--folder", sibling)).Code);
        Assert.Equal(f.Workspace, f.Profile.Load().Workspace);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task InteractiveSwitchStartsFreshAndRetainsTheOriginalChat()
    {
        using var f = new CliFixture();
        string first = Folder(f, "app"), second = Folder(f, "build output");
        await f.Ok("project", "create", "Demo", first, second);
        var run = await f.RunWith($"Before\n/projects\n/project demo {second}\nAfter\n/quit\n", true, "chat");
        Assert.True(run.Code == 0, run.Error);
        Assert.Contains("demo", run.Out);
        Assert.Contains(second, run.Out);
        Assert.Equal(2, f.Requests.Count);
        Assert.DoesNotContain(f.Requests[1].Messages, row => row.Content == "Before");
        using var store = new SessionStore(f.Profile.SessionsPath, f.Profile.Name);
        Assert.Contains(store.List(), row => row.Workspace == second);
        Assert.Contains(store.List(), row => row.Workspace == f.Workspace);
        Assert.Equal(f.Workspace, f.Profile.Load().Workspace);
    }

    [Fact]
    public async Task InvalidOrAmbiguousChoicesNeverFallBackToTheCurrentDirectory()
    {
        using var f = new CliFixture();
        await f.Ok("project", "create", "Empty");
        Assert.Equal(2, (await f.Run("project", "create", "Bad", "--use")).Code);
        Assert.Equal(2, (await f.Run("--project", "empty", "-z", "No folder")).Code);
        string folder = Folder(f, "planned");
        await f.Ok("project", "add-folder", "empty", folder, "--label", "duplicate");
        await f.Ok("project", "add-folder", "empty", f.Workspace, "--label", "duplicate");
        Assert.Equal(2, (await f.Run("chat", "--project", "empty", "--label", "duplicate", "-z", "No")).Code);
        Assert.Equal(2, (await f.Run("chat", "--project", "empty", "--workspace", f.Workspace, "-z", "No")).Code);
        Assert.Equal(2, (await f.Run("chat", "--folder", folder, "-z", "No")).Code);
        Assert.Equal(2, (await f.Run("chat", "--gateway", "--project", "empty", "-z", "No")).Code);
        Assert.Equal(2, (await f.Run("project", "use", "empty", "--model", "unwanted")).Code);
        Directory.Delete(folder);
        Assert.NotEqual(0, (await f.Run("ask", "--project", "empty", "-z", "No")).Code);
        await f.Ok("project", "remove-folder", "empty", folder);
        Assert.Equal(f.Workspace, f.Profile.Load().Workspace);
        Assert.Equal("stored-model", f.Profile.Load().Model);
        Assert.Empty(f.Requests);
    }
}
