using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Core;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string HubRepo = "publisher/Weights-GGUF";
    private const string HubRevision = "1234567890abcdef1234567890abcdef12345678";
    private const string HubLeaf = "builds/Tiny-Q4.gguf";

    private sealed class PublicGgufFixture : HttpMessageHandler
    {
        internal readonly List<Uri> Requests = [];
        internal readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal)
        {
            [HubLeaf] = GgufFixture.Model(name: "Private model header")
        };
        internal string Sha = HubRevision;
        internal Action? OnSend;
        internal bool Corrupt;
        internal TaskCompletionSource? Hold;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            Requests.Add(url);
            OnSend?.Invoke();
            if (Hold != null) await Hold.Task.WaitAsync(token);
            string type = "application/json";
            byte[] data;
            if (url.AbsolutePath == "/api/models")
                data = JsonSerializer.SerializeToUtf8Bytes(new[] { new { id = HubRepo, @private = false, likes = 2, downloads = 9 } });
            else if (url.AbsolutePath == "/api/models/" + HubRepo)
                data = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    id = HubRepo, @private = false, gated = false, disabled = false, sha = Sha,
                    siblings = Files.Select(f => new
                    {
                        rfilename = f.Key, size = f.Value.Length,
                        lfs = new { size = f.Value.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(f.Value)) }
                    })
                });
            else
            {
                string prefix = "/" + HubRepo + "/resolve/" + HubRevision + "/";
                if (!url.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                type = "application/octet-stream";
                data = Files[url.AbsolutePath[prefix.Length..]].ToArray();
                if (Corrupt) data[^1] ^= 1;
            }
            var content = new ByteArrayContent(data);
            content.Headers.ContentType = new(type);
            content.Headers.ContentLength = data.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class HubTestClock : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal TimeSpan Elapsed;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    private AgentHost HubHost(PublicGgufFixture scenario, TimeProvider? clock = null) =>
        new(_profile, options => { _routes.Enqueue(options); return _provider; })
        {
            HubConnection = () => new HubTransport(scenario),
            HubClock = clock ?? TimeProvider.System
        };

    private static Task<bool> AcceptHub(ApprovalRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(true);
    }

    private static async Task<HubBuild> Lookup(AgentHost host)
    {
        var result = await host.InspectModelHubAsync(HubRepo, AcceptHub, Token);
        return Assert.Single(Assert.IsType<HubRepository>(result).Builds);
    }

    [Fact]
    public async Task ModelHubPublicLookupPinsASelectionBeforeTheBranchChanges()
    {
        using var scenario = new PublicGgufFixture();
        using var host = HubHost(scenario);
        List<ApprovalRequest> seen = [];
        Task<bool> Review(ApprovalRequest request, CancellationToken cancellation)
        {
            Assert.Equal(seen.Count, scenario.Requests.Count);
            Assert.False(Directory.Exists(StagedFolder));
            Assert.DoesNotContain("Private model header", request.Details);
            seen.Add(request);
            return Task.FromResult(true);
        }

        var original = host.Settings;
        var hits = await host.SearchModelHubAsync("tiny model", Review, Token);
        Assert.Equal(HubRepo, Assert.Single(hits!).Repository);
        var selection = await host.InspectModelHubAsync(HubRepo, Review, Token);
        var build = Assert.Single(selection!.Builds);
        var bytes = scenario.Files[HubLeaf];
        scenario.Sha = new string('b', 40);
        var progress = new List<ModelStageProgress>();
        var result = await host.DownloadModelAsync(build, Review, new ObserveAssembly(progress.Add), Token);
        Assert.NotNull(result);
        Assert.Equal(["local_hub_search", "local_hub_inspect", "local_download"], seen.Select(r => r.ToolName));
        Assert.Contains("tiny model", seen[0].Details);
        Assert.Contains(HubRepo, seen[1].Details);
        Assert.Contains(HubNames.Manifest(build), seen[2].Details);
        Assert.Contains(result.ModelPath, seen[2].Details);
        Assert.Contains(AssemblyHash(bytes), seen[2].Details);
        Assert.Equal($"https://huggingface.co/{HubRepo}/resolve/{HubRevision}/{HubLeaf}", scenario.Requests[2].AbsoluteUri);
        Assert.Equal(Path.Join(StagedFolder, ModelFileName(bytes)), result.ModelPath);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(result.ModelPath, Token));
        Assert.Equal(result, Assert.Single(await host.ListStagedModelsAsync(Token)));
        Assert.Contains(progress, p => p is { Phase: "Downloading model" } && p.CompletedBytes == bytes.Length);
        Assert.Contains(progress, p => p is { Phase: "Verifying model" } && p.CompletedBytes == bytes.Length);
        await Assert.ThrowsAsync<IOException>(() => host.DownloadModelAsync(build, Review, token: Token));
        Assert.Equal(3, scenario.Requests.Count);
        Assert.Empty(host.Store.List());
        Assert.Empty(_provider.Requests);
        Assert.Equal(original, host.Settings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelHubMetadataNeedsASeparateDecision(bool inspect)
    {
        using var scenario = new PublicGgufFixture();
        using var host = HubHost(scenario);
        int calls = 0;
        Task<bool> Decline(ApprovalRequest _, CancellationToken token)
        {
            calls++;
            return Task.FromResult(false);
        }
        if (inspect) Assert.Null(await host.InspectModelHubAsync(HubRepo, Decline, Token));
        else Assert.Null(await host.SearchModelHubAsync("test", Decline, Token));
        Assert.Equal(1, calls);
        Assert.Empty(scenario.Requests);
        Assert.False(Directory.Exists(StagedFolder));
    }

    [Fact]
    public async Task ModelHubDeclineLeavesNoPartialFileOrAuthority()
    {
        using var scenario = new PublicGgufFixture();
        using var host = HubHost(scenario);
        var selection = await Lookup(host);
        Assert.Null(await host.DownloadModelAsync(selection, (_, _) => Task.FromResult(false), token: Token));
        Assert.Single(scenario.Requests);
        Assert.False(Directory.Exists(StagedFolder));
        int prompts = 0;
        var result = await host.DownloadModelAsync(selection, (request, token) =>
        {
            prompts++;
            return AcceptHub(request, token);
        }, token: Token);
        Assert.NotNull(result);
        Assert.Equal(1, prompts);
        Assert.Equal(2, scenario.Requests.Count);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("malformed")]
    [InlineData("first-part")]
    [InlineData("pause")]
    [InlineData("cancel")]
    public async Task ModelHubNeverPublishesAnUnverifiedFile(string reason)
    {
        using var scenario = new PublicGgufFixture();
        using var host = HubHost(scenario);
        if (reason == "changed") scenario.Corrupt = true;
        if (reason == "malformed") scenario.Files[HubLeaf] = new byte[2048];
        if (reason == "first-part") scenario.Files[HubLeaf] = GgufFixture.Split()[0];
        var selection = await Lookup(host);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var progress = new ObserveAssembly(value =>
        {
            if (value is not { Phase: "Verifying model", CompletedBytes: > 0 }) return;
            if (reason == "pause") host.Pause.Engage();
            if (reason == "cancel") cancellation.Cancel();
        });
        var error = await Record.ExceptionAsync(() => host.DownloadModelAsync(selection, AcceptHub, progress, cancellation.Token));
        Assert.NotNull(error);
        Assert.True(error is IOException or InvalidDataException or OperationCanceledException or DispatchPausedException, error.ToString());
        Assert.Equal(2, scenario.Requests.Count);
        Assert.Empty(Directory.EnumerateFileSystemEntries(StagedFolder));
        Assert.Empty(await host.ListStagedModelsAsync(Token));
        Assert.Empty(host.Store.List());
    }
}
