using System.Text;
using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed class SkillUsageTests : ToolFixture
{
    private const string Name = "release-helper";
    private const string Bundled = "systematic-debugging";
    private static string Content => SkillCatalog.Template(Name, "A private description.", "Private workflow body.");
    private string Ledger => Path.Join(Home, "skills", ".usage.json");

    private JsonElement Record(string name = Name) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Ledger)).GetProperty(name);

    private void SeedUsage(string body)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Ledger)!);
        File.WriteAllText(Ledger, body, Encoding.UTF8);
    }

    [Fact]
    public async Task DiscoveryAndPreviewLeaveTheLedgerUntouchedOnlyActivationCounts()
    {
        var catalog = new SkillCatalog(Home);
        Assert.Contains(catalog.List(), guide => guide.Name == Bundled);
        var text = catalog.Read(Bundled);
        Assert.False(File.Exists(Ledger));
        Assert.Equal(text, await catalog.ReadForUseAsync(Bundled, Token));
        var entry = Record(Bundled);
        Assert.Equal("bundled", entry.GetProperty("source").GetString());
        Assert.Equal(1, entry.GetProperty("use_count").GetInt32());
        Assert.Equal(entry.GetProperty("last_activity_at").GetString(), entry.GetProperty("last_used_at").GetString());
        Assert.False(entry.TryGetProperty("created_by", out _));
    }

    [Fact]
    public async Task NewUserTaughtGuideEditsAndArchiveHaveDistinctActivity()
    {
        var catalog = new SkillCatalog(Home);
        await catalog.SaveAsync(Name, Content, "coding", Token);
        var first = Record();
        Assert.Equal("learn", first.GetProperty("created_by").GetString());
        Assert.Equal(0, first.GetProperty("use_count").GetInt32());
        Assert.Equal("profile", first.GetProperty("source").GetString());
        await catalog.ReadForUseAsync("coding/" + Name, Token);
        await catalog.SaveAsync(Name, Content + "Extra.", cancellationToken: Token);
        var edited = Record();
        Assert.Equal(first.GetProperty("created_at").GetString(), edited.GetProperty("created_at").GetString());
        Assert.Equal(1, edited.GetProperty("patch_count").GetInt32());
        Assert.Equal(1, edited.GetProperty("use_count").GetInt32());
        Assert.Equal("learn", edited.GetProperty("created_by").GetString());
        Assert.DoesNotContain("Private workflow", edited.ToString());
        Assert.DoesNotContain("description", edited.ToString());
        Assert.DoesNotContain(Home, edited.ToString());
        await catalog.DeleteAsync(Name, Token);
        Assert.Equal("archived", Record().GetProperty("state").GetString());
        await catalog.SaveAsync(Name, Content, cancellationToken: Token);
        var fresh = Record();
        Assert.Equal("active", fresh.GetProperty("state").GetString());
        Assert.Equal(0, fresh.GetProperty("use_count").GetInt32());
        Assert.False(fresh.TryGetProperty("archived_at", out _));
    }

    [Theory]
    [InlineData(true, "learn")]
    [InlineData(false, "agent")]
    public async Task ApprovedModelCreationAndSuccessfulToolViewsCarryProvenance(bool explicitReview, string creator)
    {
        await using var tools = new WorkspaceTools(Home, null, Allow) { IsTeachingSkill = explicitReview };
        await Run(tools, "skill_manage", new { action = "create", name = Name, content = Content });
        await Run(tools, "skill_manage", new { action = "write_file", name = Name, file_path = "scripts/example.sh", file_content = "example" });
        await Run(tools, "skill_view", new { name = Name, file_path = "scripts/example.sh" });
        Assert.True((await Call(tools, "skill_view", new { name = Name, file_path = "references/absent.md" })).IsError);
        Assert.Equal(0, Record().GetProperty("use_count").GetInt32());
        await Run(tools, "skill_view", new { name = Name });
        var row = Record();
        Assert.Equal(creator, row.GetProperty("created_by").GetString());
        Assert.Equal(1, row.GetProperty("patch_count").GetInt32());
        Assert.Equal(1, row.GetProperty("view_count").GetInt32());
        Assert.Equal(1, row.GetProperty("use_count").GetInt32());
    }

    [Fact]
    public async Task FailedAndDeclinedActionsNeverCreateUsage()
    {
        await using var tools = new WorkspaceTools(Home, null, Deny);
        Assert.True((await Call(tools, "skill_manage", new { action = "create", name = Name, content = Content })).IsError);
        Assert.True((await Call(tools, "skill_view", new { name = Name })).IsError);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.Skills.ReadForUseAsync(Bundled, stop.Token));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public async Task NativeWritersPreserveExistingUpstreamFieldsAndConcurrentUses()
    {
        SeedUsage("""
            {"systematic-debugging":{"pinned":true,"use_count":"2","unknown":{"flag":"kept"}},"other":{"value":true}}
            """);
        Task<string>[] readers;
        using (await LibraryLease.AcquireAsync(new FileAccessPolicy(Home), Token))
        {
            readers = Enumerable.Range(0, 5).Select(_ => new SkillCatalog(Home).ReadForUseAsync(Bundled, Token)).ToArray();
            Assert.All(readers, read => Assert.False(read.IsCompleted));
        }
        await Task.WhenAll(readers);
        var row = Record(Bundled);
        Assert.Equal(7, row.GetProperty("use_count").GetInt32());
        Assert.True(row.GetProperty("pinned").GetBoolean());
        Assert.Equal("kept", row.GetProperty("unknown").GetProperty("flag").GetString());
        Assert.True(Record("other").GetProperty("value").GetBoolean());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Ledger));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("[]")]
    [InlineData("""{"release-helper":null}""")]
    [InlineData("""{"other":{},"other":{}}""")]
    public async Task CorruptUsageDoesNotFailAnApprovedEditOrOverwriteTheOriginal(string ledger)
    {
        SeedUsage(ledger);
        var prior = File.ReadAllBytes(Ledger);
        var catalog = new SkillCatalog(Home);
        await catalog.SaveAsync(Name, Content, cancellationToken: Token);
        Assert.Equal(Content, await catalog.ReadForUseAsync(Name, Token));
        Assert.Equal(prior, File.ReadAllBytes(Ledger));
    }

    [Fact]
    public async Task LinkedUsageIsIgnoredForBothReadsAndUpdates()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Seed("private.json", "{}");
        Directory.CreateDirectory(Path.GetDirectoryName(Ledger)!);
        File.CreateSymbolicLink(Ledger, outside);
        var catalog = new SkillCatalog(Home);
        await catalog.SaveAsync(Name, Content, cancellationToken: Token);
        Assert.Equal(Content, await catalog.ReadForUseAsync(Name, Token));
        Assert.Equal("{}", File.ReadAllText(outside));
        Assert.NotNull(new FileInfo(Ledger).LinkTarget);
    }
}
