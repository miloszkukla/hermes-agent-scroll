using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class BackupCommandTests
{
    [Fact]
    public async Task PrivateExportsAndFreshProfileRestoresRequireExplicitApply()
    {
        using var f = new CliFixture();
        f.Profile.SaveIdentity("Private fixture identity", null);
        await f.Ok("project", "create", "Release", f.Workspace);
        await f.Ok("skills", "create", "review", "--description", "Review text.", "private guide contents");
        var bundles = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skill-bundles"));
        const string definition = "name: Weekly Digest\nskills: [review]\ninstruction: private bundle contents";
        await File.WriteAllTextAsync(Path.Combine(bundles.FullName, "weekly.yaml"), definition, f.Token);
        await f.Ok("memory", "add", "private memory contents");
        await f.Ok("routines", "add", "--name", "Weekly", "--schedule", "@weekly", "--prompt", "private routine prompt");
        await f.Ok("-z", "private conversation");
        SavedInputs.Save(f.Profile, "local", [new("new", "", "", [new("private-note.md", "text/plain", "aGk=")], false)]);
        string archive = Path.Combine(f.Root, "profile copy.zip");
        var preview = await f.Ok("backup", "preview", archive, "--json");
        Assert.False(File.Exists(archive));
        Assert.False(preview.Json.GetProperty("applied").GetBoolean());
        Assert.False(preview.Json.GetProperty("encrypted").GetBoolean());
        foreach (string field in new[] { "sessions", "projects", "skills", "bundles", "routines", "localAttachments" })
            Assert.Equal(1, preview.Json.GetProperty(field).GetInt32());
        Assert.DoesNotContain("private-note.md", preview.Out);
        Assert.Contains("1 in unsent local drafts", (await f.Ok("backup", "preview", archive)).Out);
        Assert.DoesNotContain("private conversation", preview.Out);
        Assert.DoesNotContain("private memory contents", preview.Out);
        Assert.DoesNotContain("private guide contents", preview.Out);
        Assert.DoesNotContain("private bundle contents", preview.Out);
        Assert.DoesNotContain("private routine prompt", preview.Out);
        Assert.DoesNotContain("Private fixture identity", preview.Out);

        var exported = await f.Ok("backup", "export", "--output", archive, "--apply", "--json");
        Assert.True(File.Exists(archive));
        Assert.True(exported.Json.GetProperty("applied").GetBoolean());
        var bytes = await File.ReadAllBytesAsync(archive, f.Token);
        Assert.NotEqual(0, (await f.Run("backup", archive, "--apply")).Code);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(archive, f.Token));

        var plan = await f.Ok("backup", "restore", archive, "--name", "arrival", "--json");
        Assert.True(plan.Json.GetProperty("isRestore").GetBoolean());
        Assert.Equal(1, plan.Json.GetProperty("bundles").GetInt32());
        Assert.DoesNotContain("private bundle contents", plan.Out);
        Assert.Equal(1, plan.Json.GetProperty("localAttachments").GetInt32());
        string destination = plan.Json.GetProperty("destinationHome").GetString()!;
        Assert.False(Directory.Exists(destination));
        Assert.DoesNotContain("private conversation", plan.Out);
        var restored = await f.Ok("restore", archive, "--name", "arrival", "--apply", "--json");
        Assert.True(restored.Json.GetProperty("applied").GetBoolean());
        Assert.True(Directory.Exists(destination));
        Assert.Equal(definition, await File.ReadAllTextAsync(Path.Combine(destination, "skill-bundles", "weekly.yaml"), f.Token));
        var target = new Profile(f.Root, "arrival").Load();
        Assert.Equal(AccessMode.Chat, target.Access);
        Assert.False(target.CatchUpMissed);
        Assert.False(target.AutoReview);
        Assert.Null(target.Workspace);
        Assert.True((await f.Ok("-p", "arrival", "cron", "list", "--json")).Json[0].GetProperty("paused").GetBoolean());
        Assert.False((await f.Ok("cron", "list", "--json")).Json[0].GetProperty("paused").GetBoolean());
        Assert.Contains("private guide contents", (await f.Ok("-p", "arrival", "skills", "show", "review")).Out);
        Assert.Contains("private memory contents", (await f.Ok("-p", "arrival", "memory")).Out);
        Assert.Equal("Release", (await f.Ok("-p", "arrival", "project", "list", "--json")).Json[0].GetProperty("name").GetString());
        Assert.NotEqual(0, (await f.Run("restore", archive, "--name", "arrival", "--apply")).Code);
        Assert.Equal("profile-private", f.Profile.Load().Instructions);
        Assert.Single(f.Requests);
    }

    [Fact]
    public async Task PreviewInAnEmptyDataRootCannotCreateSourceOrDestinationProfiles()
    {
        using var f = new CliFixture();
        string archive = Path.Combine(f.Root, "profile.zip");
        f.Profile.SaveIdentity("Synthetic identity", null);
        await f.Ok("backup", "-o", archive, "--apply");
        string root = Path.Combine(f.Root, "empty home");

        async Task<int> RunAsync(params string[] args)
        {
            var app = f.App(TextReader.Null, TextWriter.Null, TextWriter.Null);
            return await app.RunAsync(["--home", root, .. args], f.Token);
        }

        Assert.NotEqual(0, await RunAsync("backup", Path.Combine(f.Root, "none.zip"), "--apply"));
        Assert.False(Directory.Exists(root));
        Assert.Equal(0, await RunAsync("restore", "--input", archive, "--name", "trial"));
        Assert.False(Directory.Exists(root));
        Assert.Equal(0, await RunAsync("restore", archive, "--name", "trial", "--apply"));
        Assert.Equal("trial", Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(root, "profiles")))));
    }

    [Fact]
    public async Task ConflictsAndUntrustedArchivesDoNotWriteProfilesOrArchives()
    {
        using var f = new CliFixture();
        string archive = Path.Combine(f.Root, "ordinary.zip");
        Assert.Equal(2, (await f.Run("backup", archive, "--yes")).Code);
        Assert.Equal(2, (await f.Run("backup", archive, "--apply", "--dry-run")).Code);
        Assert.Equal(2, (await f.Run("backup", "preview", archive, "--apply")).Code);
        Assert.Equal(2, (await f.Run("backup", archive, "-o", archive, "--apply")).Code);
        Assert.False(File.Exists(archive));
        string nested = Path.Combine(f.Profile.Home, "nested.zip");
        Assert.NotEqual(0, (await f.Run("backup", nested, "--apply")).Code);
        Assert.False(File.Exists(nested));

        await File.WriteAllBytesAsync(archive, [0, 1, 2, 3], f.Token);
        Assert.Equal(2, (await f.Run("restore", archive, "--apply")).Code);
        Assert.Equal(2, (await f.Run("-p", "wrong", "restore", archive, "--name", "fresh", "--apply")).Code);
        Assert.NotEqual(0, (await f.Run("restore", archive, "--name", "fresh", "--apply")).Code);
        Assert.Equal(["default"], f.Profile.Names());
    }
}
