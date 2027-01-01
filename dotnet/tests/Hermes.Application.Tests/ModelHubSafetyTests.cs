using Hermes.Core;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("other-host")]
    [InlineData("forged")]
    [InlineData("later")]
    [InlineData("expired-at-consent")]
    [InlineData("paused-at-consent")]
    [InlineData("credential-at-consent")]
    public async Task ModelHubAuthorityMustSurviveThroughNewApproval(string change)
    {
        using var scenario = new PublicGgufFixture();
        var clock = new HubTestClock();
        using var host = HubHost(scenario, clock);
        var selected = await Lookup(host);
        using var other = HubHost(scenario);
        AgentHost owner = change == "other-host" ? other : host;
        if (change == "forged")
            selected = new HubBuild(selected.Repository, selected.Commit, selected.Label, selected.Members, selected.Fit);
        if (change == "later") clock.Elapsed = TimeSpan.FromMinutes(30);
        int offers = 0;
        var error = await Record.ExceptionAsync(() => owner.DownloadModelAsync(selected, (request, token) =>
        {
            offers++;
            if (change == "expired-at-consent") clock.Elapsed = TimeSpan.FromHours(1);
            if (change == "paused-at-consent") host.Pause.Engage();
            if (change == "credential-at-consent") host.ConfigureTemporary(host.Settings, HubLeaf);
            return AcceptHub(request, token);
        }, token: Token));
        Assert.IsAssignableFrom<InvalidOperationException>(error);
        Assert.Equal(change.EndsWith("-at-consent", StringComparison.Ordinal) ? 1 : 0, offers);
        Assert.Single(scenario.Requests);
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Fact]
    public async Task ModelHubLookupAndTransferCannotOverlapOnTheSameHost()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scenario = new PublicGgufFixture();
        using var host = HubHost(scenario);
        var selected = await Lookup(host);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        scenario.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnSend = () => started.TrySetResult();
        var inFlight = host.SearchModelHubAsync("test", AcceptHub, cancellation.Token);
        await started.Task.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DownloadModelAsync(selected, AcceptHub, token: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StageModelAsync(SourceGguf(), AcceptHub, Token));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight);
        scenario.Hold.TrySetResult();
        Assert.Equal(2, scenario.Requests.Count);
        Assert.NotNull(await host.DownloadModelAsync(selected, AcceptHub, token: Token));
        Assert.Equal(3, scenario.Requests.Count);
    }

    [Theory]
    [InlineData("https://example.invalid/x")]
    [InlineData("private\nrepo")]
    [InlineData("u/../repo")]
    [InlineData("user/token?data")]
    [InlineData("owner/sk-abcdefghijklm")]
    [InlineData("not@public")]
    [InlineData("\u202Eprefix")]
    [InlineData("two//parts")]
    [InlineData("hf_abcdefghijklmnopqrstuvwxyz")]
    public async Task ModelHubRejectsConcealedOrAmbiguousMetadataBeforeAdmission(string name)
    {
        using var scenario = new PublicGgufFixture();
        using var host = HubHost(scenario);
        var reviews = 0;
        Task<bool> Offer(ApprovalRequest request, CancellationToken ct)
        {
            reviews++;
            return AcceptHub(request, ct);
        }
        await Assert.ThrowsAsync<ArgumentException>(() => host.InspectModelHubAsync(name, Offer, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => host.SearchModelHubAsync(name, Offer, Token));
        Assert.Empty(scenario.Requests);
        Assert.Equal(0, reviews);
    }

    [Fact]
    public async Task ModelHubDoesNotStartAnotherPartWhenANameBecomesSensitive()
    {
        if (!ModelStore.HubSplitSupported) return;
        using var scenario = new PublicGgufFixture();
        scenario.Files.Clear();
        var parts = GgufFixture.Split(true);
        for (int i = 0; i < parts.Length; i++)
            scenario.Files.Add($"sub/tiny-0000{i + 1}-of-00003.gguf", parts[i]);
        using var host = HubHost(scenario);
        var selected = await Lookup(host);
        scenario.OnSend = () => host.ConfigureTemporary(host.Settings, selected.Members[1].Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.DownloadModelAsync(selected, AcceptHub, token: Token));
        Assert.Equal(2, scenario.Requests.Count);
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Fact]
    public async Task ModelHubRejectsKnownCredentialsEvenWithoutATokenPrefix()
    {
        using var scenario = new PublicGgufFixture();
        using var host = HubHost(scenario);
        const string credential = "a-private-value";
        host.ConfigureTemporary(host.Settings, credential);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.InspectModelHubAsync(credential + "/Model", AcceptHub, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.SearchModelHubAsync(credential, AcceptHub, Token));
        Assert.Empty(scenario.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelHubSplitAsksAgainAboutTheAssembledOutput(bool allow)
    {
        if (!ModelStore.HubSplitSupported) return;
        using var scenario = new PublicGgufFixture();
        scenario.Files.Clear();
        var parts = GgufFixture.Split(true);
        for (int i = 0; i < parts.Length; i++)
            scenario.Files.Add($"sub/tiny-0000{i + 1}-of-00003.gguf", parts[i]);
        using var host = HubHost(scenario);
        var selected = await Lookup(host);
        var actions = new List<string>();
        var expected = GgufFixture.Combined();
        var result = await host.DownloadModelAsync(selected, (request, _) =>
        {
            actions.Add(request.ToolName);
            Assert.Contains(HubNames.Manifest(selected), request.Details);
            if (actions.Count == 1) Assert.Single(scenario.Requests);
            else
            {
                Assert.Equal(4, scenario.Requests.Count);
                Assert.Contains(AssemblyHash(expected), request.Details);
                Assert.Contains(Path.Join(StagedFolder, ModelFileName(expected)), request.Details);
            }
            return Task.FromResult(actions.Count == 1 || allow);
        }, token: Token);
        Assert.Equal(["local_download", "local_merge"], actions);
        Assert.Equal(scenario.Files.Keys, scenario.Requests.Skip(1).Select(url => url.AbsolutePath.Split(HubRevision + "/")[1]));
        Assert.Equal(allow, result != null);
        if (allow)
        {
            Assert.Equal(expected, File.ReadAllBytes(result!.ModelPath));
            Assert.Equal(result.ModelPath, Assert.Single(Directory.EnumerateFiles(StagedFolder)));
        }
        else
        {
            Assert.Empty(await host.ListStagedModelsAsync(Token));
            if (Directory.Exists(StagedFolder)) Assert.Empty(Directory.EnumerateFileSystemEntries(StagedFolder));
        }
    }
}
