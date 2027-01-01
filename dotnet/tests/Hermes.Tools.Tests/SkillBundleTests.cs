using System.Text;
using System.Text.Json;

namespace Hermes.Tools.Tests;

public sealed partial class SkillBundleTests : ToolFixture
{
    private string Ledger => Path.Join(Home, "skills", ".usage.json");
    private string Bundles => Path.Join(Home, "skill-bundles");

    private string Definition(string file, string yaml)
    {
        Directory.CreateDirectory(Bundles);
        string path = Path.Join(Bundles, file);
        File.WriteAllText(path, yaml);
        return path;
    }

    private string Guide(string name, string text = "Private directions", string? category = null)
    {
        var path = Path.Join(Home, "skills", category, name);
        Directory.CreateDirectory(path);
        string file = Path.Join(path, "SKILL.md");
        File.WriteAllText(file, SkillCatalog.Template(name, "A guide", text));
        return file;
    }

    [Fact]
    public async Task EditReviewIsReadOnlyAndTheYamlRoundTripsWithoutChangingTheInstructions()
    {
        var catalog = new SkillBundleCatalog(Home);
        Assert.Empty(catalog.List());
        var skills = new[] { "local-guide", "dev/check" };
        const string instruction = "Review \"steps\" \\ files\nDo not send. Ω 🔍";
        var create = catalog.ReviewSave("QA + Run", skills, "A short check", instruction);
        Assert.False(Directory.Exists(Home));
        Assert.Null(create.Before);
        Assert.Null(create.BeforeYaml);
        Assert.Equal("qa-run.yaml", create.FileName);
        skills[0] = "changed";
        await catalog.ApplyAsync(create, Token);
        string path = Path.Join(Bundles, create.FileName);
        Assert.Equal(create.AfterYaml, File.ReadAllText(path));
        var info = Assert.Single(catalog.List());
        Assert.Equal("qa-run", info.Slug);
        Assert.Equal("QA + Run", info.Name);
        Assert.Equal(["local-guide", "dev/check"], info.Skills);
        Assert.Equal("A short check", info.Description);
        Assert.Equal(instruction, info.Instruction);
        Assert.Empty(catalog.Issues);
        Assert.False(File.Exists(Ledger));
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewSave(info.Name, ["other"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ApplyAsync(create, Token));
        var replace = catalog.ReviewSave(info.Name, ["other"], overwrite: true);
        Assert.Equal(create.AfterYaml, replace.BeforeYaml);
        Assert.Equal(create.AfterYaml, File.ReadAllText(path));
        await catalog.ApplyAsync(replace, Token);
        Assert.Equal(replace.AfterYaml, File.ReadAllText(path));
        var deleted = catalog.ReviewDelete("QA_RUN");
        Assert.Equal(replace.AfterYaml, deleted.BeforeYaml);
        Assert.Null(deleted.AfterYaml);
        Assert.Null(deleted.After);
        Assert.True(File.Exists(path));
        await catalog.ApplyAsync(deleted, Token);
        Assert.False(File.Exists(path));
        Assert.Empty(catalog.List());
    }

    [Fact]
    public void DiscoveryAcceptsBlockAndInlineListsAndDetectsContentChangesWithAStableClock()
    {
        var catalog = new SkillBundleCatalog(Home);
        var path = Definition("zebra.yml", "\uFEFFname: Last + Run\nskills: [one, two]\ndescription: Hello\n");
        Definition("Alpha_name.yaml", "skills:\n- two\ninstruction: |-\n  Do one.\n  Do two.\n");
        var first = catalog.Reload();
        Assert.Equal(2, first.Total);
        Assert.Equal(["alpha-name", "last-run"], first.Added.Select(b => b.Slug));
        Assert.Empty(first.Removed);
        var firstName = Assert.IsType<SkillBundleInfo>(catalog.Get("Alpha_Name"));
        Assert.Equal("Do one.\nDo two.", firstName.Instruction);
        Assert.Equal("Load 1 skills as a bundle", firstName.Description);
        Assert.Equal("Last + Run", catalog.Get("/last-run")?.Name);
        Assert.Equal("zebra.yml", catalog.ResolveCommand("/LAST_RUN")?.FileName);
        Assert.Null(catalog.ResolveCommand("last-run extra"));
        Assert.Null(catalog.ResolveCommand("last+run"));
        Assert.Null(catalog.ResolveCommand("//last-run"));
        var mtime = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("Hello", "World"), Encoding.UTF8);
        File.SetLastWriteTimeUtc(path, mtime);
        Assert.Equal("World", catalog.Get("last-run")?.Description);
        File.Delete(path);
        Definition("beta.yml", "skills: [two]");
        var next = catalog.Reload();
        Assert.Equal("beta", Assert.Single(next.Added).Slug);
        Assert.Equal("World", Assert.Single(next.Removed).Description);
        Assert.Equal("alpha-name", Assert.Single(next.Unchanged));
        Assert.Empty(catalog.Issues);
    }

    [Fact]
    public async Task EditUsesReviewedFileEvenWhenItsNameAndExtensionDoNotMatchTheKey()
    {
        var catalog = new SkillBundleCatalog(Home);
        var path = Definition("manual.yml", "name: release-check\nskills: [guide-one]\n");
        var review = catalog.ReviewSave("release check", ["guide-two"], overwrite: true);
        Assert.Equal("manual.yml", review.FileName);
        await catalog.ApplyAsync(review, Token);
        Assert.Contains("guide-two", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Join(Bundles, "release-check.yaml")));
        await catalog.ApplyAsync(catalog.ReviewDelete("release_check"), Token);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task OrderedActivationShowsMissingAndDisabledMembersAndRecordsOnlyOnceAfterAdmission()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("check.yaml", "name: Check Run\nskills: [dev/b, a, miss, a, disabled, dev/b, b]\ninstruction: Check the result.\n");
        Guide("a", "Directions A");
        Guide("b", "Directions B", "dev");
        Guide("disabled", "Do not include");
        var disabled = new HashSet<string> { "disabled" };
        var review = catalog.ReviewInvocation("/check_run", "/clear {literal}", disabled);
        Assert.Equal(["b", "a"], review.Loaded);
        Assert.Equal("miss", Assert.Single(review.Missing));
        Assert.Equal("disabled", Assert.Single(review.Disabled));
        Assert.StartsWith("[IMPORTANT: The user has invoked the \"Check Run\" skill bundle, loading 2 skills together.", review.Prompt);
        Assert.Contains("Skills loaded: b, a\nSkills missing (skipped): miss", review.Prompt);
        Assert.Contains("Skills disabled for this platform (skipped): disabled", review.Prompt);
        Assert.Contains("Bundle instruction: Check the result.\n\nUser instruction: /clear {literal}", review.Prompt);
        Assert.DoesNotContain("Do not include", review.Prompt);
        Assert.DoesNotContain(Home, review.Prompt);
        Assert.True(review.Prompt.IndexOf("Directions B", StringComparison.Ordinal) <
            review.Prompt.IndexOf("Directions A", StringComparison.Ordinal));
        Assert.False(File.Exists(Ledger));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RecordUseAsync(review, Token));
        Assert.Equal(review.Prompt, catalog.CheckInvocation(review, disabled));
        Assert.False(File.Exists(Ledger));
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => catalog.RecordUseAsync(review, Token)));
        var ledger = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Ledger));
        Assert.Equal(["a", "b"], ledger.EnumerateObject().Select(p => p.Name).Order());
        foreach (var row in ledger.EnumerateObject())
        {
            Assert.Equal(1, row.Value.GetProperty("use_count").GetInt32());
            Assert.Equal("profile", row.Value.GetProperty("source").GetString());
            Assert.False(row.Value.TryGetProperty("view_count", out _));
        }
        Assert.DoesNotContain("Directions", ledger.ToString());
        Assert.Throws<InvalidOperationException>(() => catalog.CheckInvocation(review, disabled));
    }

    [Fact]
    public void DocumentedDebuggingBundleResolvesBothPackagedGuidesInOrder()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("bug-hunt.yaml", """
            name: Bug Hunt
            description: Inspect the code and trace a bug.
            skills:
              - codebase-inspection
              - systematic-debugging
            instruction: Explain the cause before suggesting a fix.
            """);
        var preview = catalog.ReviewInvocation("/bug-hunt", "Why does the export omit the last row?");
        Assert.Equal(["codebase-inspection", "systematic-debugging"], preview.Loaded);
        Assert.Empty(preview.Missing);
        Assert.Empty(preview.Disabled);
        Assert.Equal(preview.Prompt, catalog.CheckInvocation(preview));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public void ProfileSkillsOverridePackagesAndBundlesOverrideSkillsWithoutRecursing()
    {
        var catalog = new SkillBundleCatalog(Home);
        const string key = "systematic-debugging";
        Definition(key + ".yaml", "skills: [systematic-debugging]");
        Assert.Equal(key, catalog.ResolveCommand("/systematic_debugging")?.Slug);
        var packaged = catalog.ReviewInvocation(key);
        Assert.Equal(key, Assert.Single(packaged.Loaded));
        Guide(key, "Local override");
        Assert.Throws<IOException>(() => catalog.CheckInvocation(packaged));
        Assert.Contains("Local override", catalog.ReviewInvocation(key).Prompt);
    }

    [Fact]
    public void BareNamesNeverSelectAnAmbiguousCategory()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("check.yaml", "skills: [test-check]");
        Guide("test-check", "Guide A", "code");
        Guide("test-check", "Guide B", "notes");
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check"));
        Definition("check.yaml", "skills: [notes/test-check]");
        var result = catalog.ReviewInvocation("check");
        Assert.Contains("Guide B", result.Prompt);
        Assert.DoesNotContain("Guide A", result.Prompt);
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check", disabled: new HashSet<string> { "test-check" }));
    }
}
