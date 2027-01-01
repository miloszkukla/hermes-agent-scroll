using Hermes.Application;
using Hermes.Core;
using static Hermes.Cli.Tests.ModelHubFixture;

namespace Hermes.Cli.Tests;

public sealed class ModelHubCommandsTests
{
    [Fact]
    public async Task SearchShowsOnlyAnonymousPublicCountersAndNeverOpensARepository()
    {
        using var fixture = new ModelHubFixture();
        var result = await fixture.RunAsync(["search", Query]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal("search " + Query, Assert.Single(fixture.Calls));
        Assert.Equal("local_hub_search", Assert.Single(fixture.Approved));
        Assert.Contains("Profile   demo", result.Error);
        Assert.Contains(Query, result.Error);
        Assert.Contains(Repo + "   12,345 downloads   37 likes", result.Out);
        Assert.DoesNotContain("verify", result.Out);
        Assert.False(fixture.ProviderAttempted);
    }

    [Fact]
    public async Task RemoteInspectionShowsCommitFirstPathsAndRoughFitsWithoutTransfer()
    {
        using var fixture = new ModelHubFixture();
        var result = await fixture.RunAsync(["remote", Repo]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal("inspect " + Repo, Assert.Single(fixture.Calls));
        Assert.Equal("local_hub_inspect", Assert.Single(fixture.Approved));
        Assert.Contains(Revision, result.Out);
        Assert.Contains(Standalone + "   1 file   1,024 bytes", result.Out);
        Assert.Contains(Split + "   2 parts   3,072 bytes", result.Out);
        Assert.Contains("About 4 GiB", result.Out);
        Assert.Null(fixture.Selected);
        Assert.False(fixture.ProviderAttempted);
    }

    [Fact]
    public async Task EmptyResultsAndUnlistedSelectionsNeverRequestDownloadPermission()
    {
        using var none = new ModelHubFixture { Hits = [] };
        Assert.Contains("No public GGUF matches", (await none.RunAsync(["search", Query])).Out);
        using var empty = new ModelHubFixture { Snapshot = new(Repo, Revision, []) };
        Assert.Contains("No eligible text-model", (await empty.RunAsync(["remote", Repo])).Out);
        using var missing = new ModelHubFixture();
        var result = await missing.RunAsync(["download", Repo, Standalone.ToLowerInvariant()]);
        Assert.Equal(1, result.Code);
        Assert.Contains("No exact eligible path", result.Error);
        Assert.Single(missing.Approved);
        Assert.Null(missing.Selected);
    }

    [Theory]
    [InlineData(Standalone, 0)]
    [InlineData(Split, 1)]
    public async Task InstallUsesTheIssuedObjectOneInspectionAndEveryRequiredConfirmation(string selected, int index)
    {
        using var fixture = new ModelHubFixture();
        fixture.Buffer("yes\rprevious approval\r");
        var result = await fixture.RunAsync(["download", Repo, selected]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(["inspect " + Repo, "download " + selected], fixture.Calls);
        var build = fixture.Snapshot.Builds[index];
        Assert.Same(build, fixture.Selected);
        if (build.Split)
            Assert.Equal(["local_hub_inspect", "local_download", "local_merge"], fixture.Approved);
        else
            Assert.Equal(["local_hub_inspect", "local_download"], fixture.Approved);
        Assert.Equal(fixture.Approved.Count, fixture.Challenges);
        foreach (var member in build.Members)
        {
            Assert.Contains(member.Path, result.Error);
            Assert.Contains(member.Sha256, result.Error);
        }
        Assert.Contains(Revision, result.Error);
        Assert.Contains("Check the license", result.Error);
        Assert.Contains("100%", result.Error);
        Assert.Contains("Verifying model", result.Error);
        Assert.Equal(1, fixture.Publications);
        string digest = build.Split ? Assembled : build.Members[0].Sha256;
        string path = fixture.Target(digest, build.Split ? build.Bytes - 100 : build.Bytes);
        Assert.Contains(path, result.Out);
        Assert.Contains("hermes-dotnet --profile demo local verify", result.Out);
        Assert.Contains("local verify " + Path.GetFileName(path), result.Out);
        Assert.DoesNotContain(Hidden, result.Error + result.Out);
        Assert.False(fixture.ProviderAttempted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AnyApprovalCanBeDeclinedWithoutPublishingOrAdvancing(int decline)
    {
        using var fixture = new ModelHubFixture { Answer = (i, answer) => i == decline ? "" : answer };
        var result = await fixture.RunAsync(["download", Repo, Split]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("declined", result.Error);
        Assert.Equal(decline - 1, fixture.Approved.Count);
        Assert.Equal(decline, fixture.Challenges);
        Assert.Equal(0, fixture.Publications);
        Assert.Empty(result.Out);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("search", "x")]
    [InlineData("search", "bad", "query")]
    [InlineData("search", " " + Query)]
    [InlineData("search", "hf_" + Hidden)]
    [InlineData("search", "sk-" + Hidden)]
    [InlineData("search", "a\u202eb")]
    [InlineData("search", Query, "--" + Hidden)]
    [InlineData("remote", "owner")]
    [InlineData("remote", "a/../b")]
    [InlineData("remote", "https://example.invalid/" + Hidden)]
    [InlineData("remote", "owner/hf_" + Hidden)]
    [InlineData("remote", Repo, Standalone)]
    [InlineData("download", Repo)]
    [InlineData("download", Repo, "any.bin")]
    [InlineData("download", Repo, "../" + Standalone)]
    [InlineData("download", Repo, "/" + Standalone)]
    [InlineData("download", Repo, "Q4\\" + Standalone)]
    [InlineData("download", Repo, Standalone + "?token=" + Hidden)]
    [InlineData("download", Repo, "model-00002-of-00002.gguf")]
    [InlineData("download", Repo, "model-00001-of-00033.gguf")]
    [InlineData("download", Repo, "model-1-of-2.gguf")]
    [InlineData("download", Repo, "mmproj-model.gguf")]
    [InlineData("download", Repo, "hf_" + Hidden + ".gguf")]
    [InlineData("download", Repo, Standalone, "extra")]
    [InlineData("download", Repo, Standalone, "--yes")]
    [InlineData("download", Repo, Standalone, "--portal")]
    [InlineData("remote", Repo, "--json")]
    [InlineData("remote", Repo, "--format", "stream-json")]
    [InlineData("remote", Repo, "--provider", Hidden)]
    [InlineData("search", Query, "--quiet")]
    [InlineData("search", Query, "--interactive")]
    [InlineData("search", Query, "--gateway")]
    public async Task MalformedUnsafeOrMachineArgumentsAreRejectedBeforeAnyLookup(params string[] args)
    {
        using var fixture = new ModelHubFixture();
        var result = await fixture.RunAsync(args);
        Assert.Equal(2, result.Code);
        Assert.DoesNotContain(Hidden, result.Error + result.Out);
        Assert.Empty(fixture.Calls);
        Assert.False(fixture.ProviderAttempted);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task BackgroundOrUnattendedCallsNeverStart(bool attended, bool foreground)
    {
        using var fixture = new ModelHubFixture { Foreground = foreground };
        var result = await fixture.RunAsync(["download", Repo, Standalone], attended);
        Assert.Equal(2, result.Code);
        Assert.Empty(fixture.Calls);
        Assert.Contains("foreground terminal", result.Error);
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData("skip")]
    [InlineData("twice")]
    [InlineData("oversized")]
    [InlineData("many-lines")]
    [InlineData("missing")]
    [InlineData("hidden")]
    [InlineData("wrong-scope")]
    [InlineData("return")]
    [InlineData("lost-destination")]
    [InlineData("different-file")]
    [InlineData("throw")]
    [InlineData("unexpected-path")]
    [InlineData("missing-merge")]
    [InlineData("post-transfer")]
    public async Task UntrustedDiagnosticsAndUnreviewedResultsNeverReachTheTerminal(string problem)
    {
        using var fixture = new ModelHubFixture { Fault = problem };
        var result = await fixture.RunAsync(["download", Repo, Split]);
        Assert.Equal(1, result.Code);
        Assert.DoesNotContain(Hidden, result.Error);
        Assert.Empty(result.Out);
        Assert.False(fixture.ProviderAttempted);
    }

    [Theory]
    [InlineData("bad repository")]
    [InlineData("bad fit")]
    [InlineData("different commit")]
    [InlineData("ambiguous path")]
    [InlineData("negative counter")]
    public async Task UnexpectedMetadataNeverReachesTheTerminal(string issue)
    {
        var build = Build(1);
        var bad = new HubBuild(Repo, issue == "different commit" ? new string('a', 40) : Revision, Hidden,
            build.Members, issue == "bad fit" ? "\u001b[0m" + Hidden : "rough fit");
        var snapshot = new HubRepository(issue == "bad repository" ? Hidden : Repo, Revision,
            issue == "ambiguous path" ? [build, bad] : [bad]);
        using var fixture = new ModelHubFixture { Snapshot = snapshot, Hits = [new(Repo, 0, -1)] };
        var result = await fixture.RunAsync(issue == "negative counter" ? ["search", Query] : ["remote", Repo]);
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Out);
        Assert.DoesNotContain(Hidden, result.Error);
    }
}
