using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class BundleCommandTests
{
    private static string PathFor(CliFixture f) => Path.Combine(f.Profile.Home, "skill-bundles", "release-check.yaml");

    private static readonly string[] Create =
    [
        "bundles", "create", "Release Check", "--skill", "guide-one", "-s", "dev/guide-two",
        "-d", "Check both guides", "-i", "Verify exact outputs.", "--yes"
    ];

    [Fact]
    public async Task EditReviewIsExactAndDiscoveryIsProfileLocal()
    {
        using var f = new CliFixture();
        string path = PathFor(f);
        var decline = await f.RunWith("n\n", true, Create);
        Assert.NotEqual(0, decline.Code);
        Assert.Contains("Create this skill bundle?", decline.Error);
        Assert.Contains("Allow once?", decline.Error);
        Assert.False(File.Exists(path));
        var accepted = await f.RunWith("y\n", true, Create);
        Assert.True(accepted.Code == 0, accepted.Error);
        Assert.Contains("/release-check", accepted.Out);
        Assert.Contains(File.ReadAllText(path), accepted.Error);
        var list = await f.Ok("bundles");
        Assert.Contains("Release Check", list.Out);
        Assert.Contains("/release-check", list.Out);
        Assert.Contains("guide-one", list.Out);
        Assert.Contains("dev/guide-two", list.Out);
        var show = await f.Ok("bundles", "show", "/release_check");
        Assert.Contains("Verify exact outputs.", show.Out);
        Assert.Contains("release-check.yaml", show.Out);
        var raw = await f.Ok("bundles", "show", "Release Check", "--json");
        Assert.Equal("Check both guides", raw.Json.GetProperty("description").GetString());
        Assert.Equal(2, raw.Json.GetProperty("skills").GetArrayLength());
        var changed = await f.Ok("bundles", "reload", "--json");
        Assert.Equal(1, changed.Json.GetProperty("total").GetInt32());
        var other = await f.Ok("bundles", "list", "--profile", "other");
        Assert.DoesNotContain("Release Check", other.Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task OverwriteRequiresTheFlagAndFreshConsentAndDeletionLeavesOtherFilesAlone()
    {
        using var f = new CliFixture();
        string path = PathFor(f);
        var created = await f.RunWith("yes\n", true, Create);
        Assert.True(created.Code == 0, created.Error);
        string before = File.ReadAllText(path);
        string[] changed = ["bundles", "create", "Release Check", "-s", "replacement", "--instruction", "New directions."];
        Assert.NotEqual(0, (await f.RunWith("yes\n", true, changed)).Code);
        var decline = await f.RunWith("n\n", true, [.. changed, "--force", "--yes"]);
        Assert.NotEqual(0, decline.Code);
        Assert.Contains(before, decline.Error);
        Assert.Contains("New directions.", decline.Error);
        Assert.Equal(before, File.ReadAllText(path));
        var overwrite = await f.RunWith("yes\n", true, [.. changed, "-f"]);
        Assert.True(overwrite.Code == 0, overwrite.Error);
        string after = File.ReadAllText(path);
        Assert.NotEqual(before, after);
        Assert.Contains(after, overwrite.Error);
        var denied = await f.RunWith("\n", true, "bundles", "delete", "Release Check", "--yes");
        Assert.NotEqual(0, denied.Code);
        Assert.Contains(after, denied.Error);
        Assert.Equal(after, File.ReadAllText(path));
        string sibling = Path.Combine(f.Profile.Home, "skill-bundles", "notes.md");
        File.WriteAllText(sibling, "Keep this document.");
        var deleted = await f.RunWith("y\n", true, "bundles", "delete", "/release-check");
        Assert.True(deleted.Code == 0, deleted.Error);
        Assert.False(File.Exists(path));
        Assert.Equal("Keep this document.", File.ReadAllText(sibling));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("guide-one\n/cancel\n", false)]
    [InlineData("guide-one\n", false)]
    [InlineData("guide-one\nsecond\n\nn\n", false)]
    [InlineData("guide-one\nsecond\n\ny\n", true)]
    public async Task InteractiveMembersDoNotBypassTheEditReview(string lines, bool save)
    {
        using var f = new CliFixture();
        var run = await f.RunWith(lines, true, "bundles", "create", "Release Check", "--yes");
        Assert.Equal(save, File.Exists(PathFor(f)));
        if (save)
        {
            Assert.Equal(0, run.Code);
            Assert.Contains("Allow once?", run.Error);
            using var host = new AgentHost(f.Profile, f.CreateProvider);
            Assert.Equal(["guide-one", "second"], Assert.Single(host.Bundles.List()).Skills);
        }
        else Assert.NotEqual(0, run.Code);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("create", "Release Check", "-s", "a", "--yes")]
    [InlineData("delete", "Release Check", "--yes")]
    [InlineData("create", "Release Check", "-s", "a", "--json")]
    [InlineData("create", "Release Check", "--skills", "a")]
    [InlineData("create", "Release Check", "--interactive")]
    [InlineData("list", "--gateway")]
    [InlineData("list", "--skill", "a")]
    [InlineData("show", "one", "two")]
    [InlineData("reload", "extra")]
    [InlineData("delete", "one", "--force")]
    public async Task UnsupportedOrRedirectedEditsNeverReadAnApproval(params string[] args)
    {
        using var f = new CliFixture();
        var run = await f.RunWith("yes\n", false, ["bundles", .. args]);
        Assert.NotEqual(0, run.Code);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.False(File.Exists(PathFor(f)));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("quit")]
    [InlineData("memory")]
    [InlineData("bp")]
    [InlineData("checkpoint_diff")]
    [InlineData("s")]
    [InlineData("q")]
    [InlineData("review")]
    [InlineData("bundles")]
    public async Task BuiltInNamesCannotBeOverridden(string name)
    {
        using var f = new CliFixture();
        var run = await f.RunWith("yes\n", true, "bundles", "create", name, "-s", "guide", "--force");
        Assert.NotEqual(0, run.Code);
        Assert.DoesNotContain("Allow once?", run.Error);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.Empty(host.Bundles.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondClientCanInvalidateReplacementAndDeletion(bool delete)
    {
        using var f = new CliFixture();
        var first = await f.RunWith("yes\n", true, Create);
        Assert.True(first.Code == 0, first.Error);
        using var terminal = new TerminalDialogue();
        using var output = new StringWriter();
        string[] args = delete ? ["bundles", "delete", "Release Check"] : [.. Create, "-f"];
        var run = f.App(terminal.Input, output, terminal, true).RunAsync(["--home", f.Root, .. args], f.Token);
        await terminal.ExpectAsync("Allow once?");
        var other = await f.RunWith("yes\n", true, "bundles", "create", "Release Check", "-s", "other", "-f");
        Assert.True(other.Code == 0, other.Error);
        string changed = File.ReadAllText(PathFor(f));
        terminal.Send("yes");
        Assert.NotEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
        Assert.Equal(changed, File.ReadAllText(PathFor(f)));
        Assert.Empty(f.Requests);
    }
}
