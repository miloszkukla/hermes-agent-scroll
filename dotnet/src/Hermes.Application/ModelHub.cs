using System.Runtime.CompilerServices;
using System.Text;
using Hermes.Core;
using Hermes.LocalModels;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    internal Func<IHubTransport> HubConnection { get; init; } = static () => new HubTransport();
    internal TimeProvider HubClock { get; init; } = TimeProvider.System;
    private readonly ConditionalWeakTable<HubBuild, HubLookup> _hubBuilds = new();
    private sealed record HubLookup(FileAccessPolicy.FileStamp Profile, (long, uint) Birth, long Timestamp);
    private static readonly TimeSpan HubSelectionLifetime = TimeSpan.FromMinutes(30);

    public Task<IReadOnlyList<HubHit>?> SearchModelHubAsync(string query, ApprovalHandler approval,
        CancellationToken token = default)
    {
        if (!HubNames.Query(query))
            throw new ArgumentException("Enter a public search phrase of 2 to 80 letters, digits, spaces, periods, underscores or hyphens.");
        return ReadHubAsync<IReadOnlyList<HubHit>>(query, true, approval, data =>
        {
            var results = HubMetadata.Search(data);
            foreach (var hit in results) CheckHubText(hit.Repository);
            return results;
        }, token);
    }

    public Task<HubRepository?> InspectModelHubAsync(string repository, ApprovalHandler approval,
        CancellationToken token = default)
    {
        if (!HubNames.Repository(repository)) throw new ArgumentException("Choose a public model repository as OWNER/NAME.");
        return ReadHubAsync(repository, false, approval, data =>
        {
            var snapshot = HubMetadata.Inspect(repository, data, LocalCapacity.Detect());
            var lookup = new HubLookup(FileAccessPolicy.Stamp(Profile.Home, directory: true),
                FileAccessPolicy.DirectoryBirth(Profile.Home), HubClock.GetTimestamp());
            foreach (var build in snapshot.Builds)
            {
                if (build.Repository != repository || build.Commit != snapshot.Commit || !HubNames.ModelPath(build.FirstPath))
                    throw new InvalidDataException("The selected model repository is inconsistent.");
                CheckHubText(HubNames.Manifest(build));
                CheckHubText(build.Label);
                _hubBuilds.Add(build, lookup);
            }
            return snapshot;
        }, token);
    }

    private Task<T?> ReadHubAsync<T>(string text, bool search, ApprovalHandler approval,
        Func<byte[], T> parse, CancellationToken token) where T : class
    {
        ArgumentNullException.ThrowIfNull(approval);
        CheckHubText(text);
        return HubOperationAsync(async ct =>
        {
            using var folder = new ModelFolder(Profile.Home);
            var request = new ApprovalRequest(search ? "local_hub_search" : "local_hub_inspect",
                search ? "Search Hugging Face for public GGUF models?" : "Look up public files on Hugging Face?", $"""
                Profile   {Profile.Name}
                {(search ? "Search" : "Repository")}   {text}

                Send this {(search ? "phrase" : "repository name")} to https://huggingface.co for a public listing.
                The site can see your IP address. No account, cookies, tokens, files or chat history are sent.
                No weights will be downloaded. Installing a model needs a separate review.
                """);
            void Check()
            {
                ct.ThrowIfCancellationRequested();
                Pause.EnsureRunning();
                folder.Verify();
                CheckHubText(request.Details);
            }
            Check();
            if (!await approval(request, ct).WaitAsync(ct).ConfigureAwait(false)) return null;
            Check();
            var transport = HubConnection();
            var bytes = search ? await transport.SearchAsync(text, Check, ct).ConfigureAwait(false)
                : await transport.InspectAsync(text, Check, ct).ConfigureAwait(false);
            Check();
            T result;
            try { result = parse(bytes); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new InvalidDataException("Hugging Face did not return a usable public GGUF listing. Check the name and repository access.");
            }
            Check();
            return result;
        }, token);
    }

    public Task<StagedModel?> DownloadModelAsync(HubBuild build, ApprovalHandler approval,
        IProgress<ModelStageProgress>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(build);
        if (!_hubBuilds.TryGetValue(build, out var lookup)) throw StaleHubBuild();
        return HubOperationAsync(async ct =>
        {
            void Current()
            {
                ct.ThrowIfCancellationRequested();
                Pause.EnsureRunning();
                if (HubClock.GetElapsedTime(lookup.Timestamp) >= HubSelectionLifetime ||
                    FileAccessPolicy.Stamp(Profile.Home, directory: true) != lookup.Profile ||
                    FileAccessPolicy.DirectoryBirth(Profile.Home) != lookup.Birth)
                    throw StaleHubBuild();
            }
            Current();
            int decisions = 0;
            async Task<bool> Review(ApprovalRequest request, CancellationToken pending)
            {
                int step = Interlocked.Increment(ref decisions);
                if (step > (build.Split ? 2 : 1) || request.ToolName != (step == 1 ? "local_download" : "local_merge") ||
                    !request.Details.Contains(HubNames.Manifest(build), StringComparison.Ordinal))
                    throw new InvalidOperationException("The download review is incomplete.");
                void Check()
                {
                    if (step == 1) Current();
                    pending.ThrowIfCancellationRequested();
                    Pause.EnsureRunning();
                    CheckHubText(request.Details);
                }
                Check();
                var result = await approval(request, pending).WaitAsync(pending).ConfigureAwait(false);
                Check();
                return result;
            }
            var store = new ModelStore(Profile.Home, RedactCredentials, Pause.EnsureRunning);
            return await store.InstallHubAsync(build, HubConnection(), Review, progress, ct).ConfigureAwait(false);
        }, token);
    }

    private static InvalidOperationException StaleHubBuild() =>
        new("This model selection expired or belongs to a different profile. Look up the repository again.");

    private void CheckHubText(string value)
    {
        if (value.Length > 32768 || Encoding.UTF8.GetByteCount(value) > 32768 || value.Count(c => c == '\n') >= 128 ||
            value.Any(c => char.IsControl(c) && c is not ('\r' or '\n')) ||
            WorkspaceReferences.HasHiddenControls(value) || RedactCredentials(value) != value)
            throw new InvalidOperationException("Choose a public name and a profile that can be reviewed without sensitive or hidden text.");
    }

    private async Task<T?> HubOperationAsync<T>(Func<CancellationToken, Task<T?>> action, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        if (Interlocked.CompareExchange(ref _stagingModel, 1, 0) != 0)
            throw new InvalidOperationException("Finish or cancel the current model operation first.");
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _localLifetime.Token);
            lifetime.CancelAfter(TimeSpan.FromHours(12));
            return await Task.Run(() => action(lifetime.Token), lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_localLifetime.IsCancellationRequested)
        {
            throw new IOException("The model operation timed out. Check profile copies before trying again.");
        }
        finally { Volatile.Write(ref _stagingModel, 0); }
    }
}
