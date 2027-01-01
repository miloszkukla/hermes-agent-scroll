using Hermes.Core;
using static Hermes.Cli.Tests.ModelHubFixture;

namespace Hermes.Cli.Tests;

public sealed class ModelHubReviewTests
{
    [Theory]
    [InlineData("wrong-profile", Split, 0)]
    [InlineData("wrong-folder", Split, 1)]
    [InlineData("wrong-file", Standalone, 1)]
    public async Task ForeignOrMismatchedDestinationsAreRejectedBeforeTransfer(string issue, string path, int decisions)
    {
        using var fixture = new ModelHubFixture { Fault = issue };
        var result = await fixture.RunAsync(["download", Repo, path]);
        Assert.Equal(1, result.Code);
        Assert.Equal(decisions, fixture.Challenges);
        Assert.DoesNotContain(Hidden, result.Error);
        Assert.Empty(result.Out);
        Assert.Equal(0, fixture.Publications);
    }

    [Fact]
    public async Task WindowsReviewsKeepLogicalManifestLinesAndTheFinalTarget()
    {
        using var fixture = new ModelHubFixture { Fault = "windows" };
        var result = await fixture.RunAsync(["download", Repo, Split]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(3, fixture.Approved.Count);
        Assert.Contains(Assembled, result.Out);
    }

    [Theory]
    [InlineData("prior")]
    [InlineData("yes")]
    [InlineData("stale")]
    [InlineData("paste")]
    [InlineData("secret")]
    [InlineData("extra")]
    public async Task ReplayedPastedOrMistypedApprovalsDoNotGrantDownload(string mode)
    {
        string previous = "";
        using var fixture = new ModelHubFixture
        {
            Answer = (i, answer) =>
            {
                if (i == 1) return previous = answer;
                return mode switch
                {
                    "prior" => previous,
                    "paste" => "\u001b[200~" + answer + "\u001b[201~",
                    "stale" => "HUB",
                    "extra" => answer + "x",
                    "secret" => Hidden,
                    _ => "yes"
                };
            }
        };
        var result = await fixture.RunAsync(["download", Repo, Split]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("declined", result.Error);
        Assert.DoesNotContain(Hidden, result.Error);
        Assert.Equal(0, fixture.Publications);
        Assert.Equal("local_hub_inspect", Assert.Single(fixture.Approved));
        Assert.Empty(result.Out);
    }

    [Fact]
    public async Task ThirtyTwoPartInstallationReviewsEveryMemberAgainBeforeAssembly()
    {
        var build = Build(32);
        using var fixture = new ModelHubFixture { Size = (162, 14), Snapshot = new(Repo, Revision, [build]) };
        var result = await fixture.RunAsync(["download", Repo, build.FirstPath]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(1, fixture.Publications);
        Assert.True(fixture.Pages >= 8);
        Assert.Equal(3 + fixture.Pages, fixture.Challenges);
        foreach (var member in build.Members)
        {
            Assert.Equal(2, result.Error.Split(member.Sha256, StringSplitOptions.None).Length - 1);
            Assert.Equal(2, result.Error.Split(member.Path, StringSplitOptions.None).Length - 1);
        }
        Assert.Equal(2, result.Error.Split(Revision, StringSplitOptions.None).Length - 1);
        Assert.Contains(Assembled, result.Out);
    }

    [Fact]
    public async Task DecliningAnIntermediatePageDoesNotAuthorizeARequest()
    {
        var build = Build(32);
        using var fixture = new ModelHubFixture
        {
            Size = (90, 15), Snapshot = new(Repo, Revision, [build]),
            Answer = (i, answer) => i == 3 ? "" : answer
        };
        var result = await fixture.RunAsync(["download", Repo, build.FirstPath]);
        Assert.True(result.Code == 0, result.Error);
        Assert.Equal(2, fixture.Pages);
        Assert.Equal("local_hub_inspect", Assert.Single(fixture.Approved));
        Assert.Equal(0, fixture.Publications);
        Assert.Empty(result.Out);
    }

    [Theory]
    [InlineData("tiny")]
    [InlineData("resize")]
    [InlineData("background")]
    [InlineData("lost during progress")]
    public async Task NoPublicationWithoutACompleteForegroundReview(string problem)
    {
        using var fixture = new ModelHubFixture();
        if (problem == "tiny") fixture.Size = (54, 10);
        fixture.Answer = (i, answer) =>
        {
            if (i == 2 && problem == "resize") fixture.Size = (120, 55);
            if (i == 2 && problem == "background") fixture.Foreground = false;
            return answer;
        };
        if (problem == "lost during progress") fixture.DuringDownload = () => fixture.Foreground = false;
        var result = await fixture.RunAsync(["download", Repo, Split]);
        Assert.Equal(1, result.Code);
        if (problem == "tiny")
        {
            Assert.Contains("Enlarge", result.Error);
            Assert.Equal(0, fixture.Challenges);
        }
        else Assert.Contains("\u001b[?1049l", result.Error);
        Assert.Empty(result.Out);
        Assert.Equal(0, fixture.Publications);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("review")]
    [InlineData("download")]
    [InlineData("assembly")]
    public async Task InterruptNeverRetriesPublishesOrUsesTheChatProvider(string when)
    {
        using var fixture = new ModelHubFixture();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (when == "before") stop.Cancel();
        if (when == "download") fixture.DuringDownload = stop.Cancel;
        fixture.Answer = (i, answer) =>
        {
            if (when == "review" && i == 1 || when == "assembly" && i == 3)
            {
                stop.Cancel();
                return "wait";
            }
            return answer;
        };
        var result = await fixture.RunAsync(["download", Repo, Split], cancel: stop);
        Assert.Equal(130, result.Code);
        Assert.Equal(0, fixture.Publications);
        Assert.Empty(result.Out);
        Assert.False(fixture.ProviderAttempted);
        if (when == "before") Assert.Empty(fixture.Calls);
        else Assert.Contains("\u001b[?1049l", result.Error);
    }

    [Fact]
    public async Task AnOldCallbackCannotShowAnotherDecision()
    {
        using var fixture = new ModelHubFixture();
        var result = await fixture.RunAsync(["remote", Repo]);
        Assert.True(result.Code == 0, result.Error);
        var callback = Assert.IsType<ApprovalHandler>(fixture.LastApproval);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            callback(new("local_hub_inspect", "Review again?", Repo), TestContext.Current.CancellationToken));
        Assert.Equal(1, fixture.Challenges);
    }
}
