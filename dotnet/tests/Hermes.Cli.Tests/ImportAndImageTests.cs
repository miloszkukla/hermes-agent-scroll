using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class ImportAndImageTests
{
    [Fact]
    public async Task OpenClawBothSourceFormsPreviewBeforeExplicitApplyAndDoNotIncludeSessions()
    {
        using var f = new CliFixture();
        string root = Directory.CreateDirectory(Path.Combine(f.Root, "source")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "openclaw.json"),
            """{"agents":{"defaults":{"model":"anthropic/example"}}}""", f.Token);
        await File.WriteAllTextAsync(Path.Combine(folder, "SOUL.md"), "Use a neutral tone.", f.Token);
        await File.WriteAllTextAsync(Path.Combine(folder, "MEMORY.md"), "A private preference.", f.Token);

        var preview = await f.Ok("migrate", "openclaw", root, "--name", "arrival", "--json");
        var home = preview.Json.GetProperty("destinationHome").GetString()!;
        Assert.True(preview.Json.GetProperty("isOpenClaw").GetBoolean());
        Assert.False(preview.Json.GetProperty("applied").GetBoolean());
        Assert.False(Directory.Exists(home));
        Assert.DoesNotContain("private preference", preview.Out);
        Assert.Equal(0, preview.Json.GetProperty("sessions").GetInt32());
        var duplicate = await f.Run("migrate", "openclaw", root, "--source", root, "--name", "arrival", "--apply");
        Assert.Equal(2, duplicate.Code);
        Assert.False(Directory.Exists(home));

        var imported = await f.Ok("migrate", "openclaw", "--source", root, "--name", "arrival", "--no-memory", "--apply", "--json");
        Assert.True(imported.Json.GetProperty("applied").GetBoolean());
        Assert.Equal("example", new Profile(f.Root, "arrival").Load().Model);
        Assert.Equal(0, imported.Json.GetProperty("memoryFiles").GetInt32());
        Assert.Equal("Use a neutral tone.", (await File.ReadAllTextAsync(Path.Combine(home, "SOUL.md"), f.Token)).Trim());
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ExplicitImageAndRecallPreferencesAreIndependentAndStrict()
    {
        using var f = new CliFixture();
        Assert.Null(f.Profile.Load().Images);
        Assert.False(f.Profile.Load().RecallSummaries);
        var invalid = await f.Run("config", "set", "images",
            """{"baseUrl":"https://images.test/v1","model":"small","key":"do-not-print"}""");
        Assert.Equal(2, invalid.Code);
        Assert.DoesNotContain("do-not-print", invalid.Out + invalid.Error);
        Assert.Null(f.Profile.Load().Images);

        await f.Ok("config", "set", "images",
            """{"baseUrl":"https://images.test/v1","model":"small","keyVariable":"IMAGE_TEST_CREDENTIAL"}""");
        await f.Ok("config", "set", "recall-summaries", "true");
        Assert.Equal("small", f.Profile.Load().Images?.Model);
        Assert.True(f.Profile.Load().RecallSummaries);
        Assert.Equal("stored-model", f.Profile.Load().Model);
        await f.Ok("config", "unset", "images");
        Assert.Null(f.Profile.Load().Images);
        Assert.True(f.Profile.Load().RecallSummaries);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task ImageManagementPreservesExistingFilesAndRequiresDeletionConfirmation()
    {
        using var f = new CliFixture();
        const string id = "cache/generated/images/image-00000000000000000000000000000001.png";
        string source = Path.Combine(f.Profile.Home, id);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllBytesAsync(source, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="), f.Token);
        var list = await f.Ok("images", "list", "--json");
        Assert.Equal(id, Assert.Single(list.Json.EnumerateArray()).GetString());
        string file = Path.Combine(f.Root, "first.png");
        await f.Ok("images", "export", id, file);
        var exported = await File.ReadAllBytesAsync(file, f.Token);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, exported[..8]);
        await File.WriteAllBytesAsync(file, [1, 2, 3], f.Token);
        Assert.NotEqual(0, (await f.Run("images", "export", id, file, "--yes")).Code);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(file, f.Token));
        Assert.Equal(2, (await f.Run("images", "delete", id)).Code);
        Assert.True(File.Exists(source));
        await f.Ok("images", "delete", id, "--yes");
        Assert.False(File.Exists(source));
        Assert.Empty((await f.Ok("images", "list", "--json")).Json.EnumerateArray());
        Assert.Empty(f.Requests);
    }
}
