using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Cli;

// Synthetic operators are available to tests with private streams only.
internal interface IModelHubFixture : ITerminalReviewFixture
{
    Task<IReadOnlyList<HubHit>?> SearchAsync(string query, ApprovalHandler approval, CancellationToken token);
    Task<HubRepository?> InspectAsync(string repository, ApprovalHandler approval, CancellationToken token);
    Task<StagedModel?> DownloadAsync(HubBuild build, ApprovalHandler approval,
        IProgress<ModelStageProgress> progress, CancellationToken token);
}

public sealed partial class CliApplication
{
    private const string ModelHubUsage = "Use local search \"QUERY\", local remote OWNER/REPO or local download OWNER/REPO PATH.gguf (first part for a split).";
    internal IModelHubFixture? ModelHubFixture { get; init; }

    // Unknown options may themselves contain credentials. Never repeat a malformed Hub command.
    private static bool LooksLikeModelHub(string[] args) => args.Contains("local", StringComparer.OrdinalIgnoreCase) &&
        args.Any(arg => arg.ToLowerInvariant() is "search" or "remote" or "download");

    private async Task<int> ModelHubAsync(CancellationToken token)
    {
        bool search = _args.Action == "search";
        bool download = _args.Action == "download";
        string value = _args.Require(2, ModelHubUsage);
        string? selected = _args.At(3);
        string profileName = _args.Get("profile") ?? "default";
        string? home = _args.Get("home");
        if (_args.Keys.Any(key => key is not ("profile" or "home")) ||
            !Profile.ValidName(profileName) || SecretRedactor.Redact(profileName) != profileName ||
            home != null && (!ModelHubScreen.Visible(home) || SecretRedactor.Redact(home) != home ||
                home.Contains("://", StringComparison.Ordinal) || home.StartsWith(@"\\", StringComparison.Ordinal) ||
                home.StartsWith("//", StringComparison.Ordinal)) ||
            !(search ? HubNames.Query(value) : HubNames.Repository(value)) ||
            (download ? _args.At(4) != null || !HubNames.ModelPath(selected) : selected != null))
            throw new ArgumentException(ModelHubUsage);

        var fixture = ModelHubFixture;
        bool realConsole = ReferenceEquals(input, Console.In) && ReferenceEquals(output, Console.Out) &&
            ReferenceEquals(diagnostics, Console.Error);
        if (!LocalTerminal || (fixture == null
                ? !realConsole || InputKeys != null || !ModelHubScreen.Attended
                : InputKeys == null || ReferenceEquals(input, Console.In) || ReferenceEquals(output, Console.Out) ||
                    ReferenceEquals(diagnostics, Console.Error) || !fixture.Foreground))
            throw new ArgumentException("Use an attended foreground terminal with input, output and diagnostics attached, or the desktop model library.");

        token.ThrowIfCancellationRequested();
        var keys = InputKeys ?? new TerminalPaste(() => Console.ReadKey(intercept: true), () => Console.KeyAvailable);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var screen = new ModelHubScreen(diagnostics, keys, fixture, lifetime.Token);
        var watcher = screen.WatchAsync(lifetime);
        try
        {
            screen.Check();
            var profile = new Profile(home, profileName);
            using var host = fixture == null ? new AgentHost(profile, createProvider) : null;
            bool safe(string text) => (host?.RedactCredentials(text) ?? SecretRedactor.Redact(text)) == text;
            if (!safe(value) || !safe(profile.Name) || selected != null && !safe(selected))
                throw new InvalidOperationException();
            _editor = new TerminalEditor(diagnostics, [], keys);
            _editor.EnableBracketedPaste();
            diagnostics.WriteLine("Public Hugging Face model library. Press Ctrl+C to cancel. No model will start.");
            var ct = lifetime.Token;
            string selection = search ? "Search   " + value : "Repository   " + value;
            var lookup = new ModelHubReview(screen, profile, safe, selection, search ? "local_hub_search" : "local_hub_inspect");
            if (search)
            {
                var hits = await lookup.RunAsync(approve => fixture == null
                    ? host!.SearchModelHubAsync(value, approve, ct)
                    : fixture.SearchAsync(value, approve, ct));
                if (hits == null) return Declined();
                PrintHubHits(hits, safe);
                return 0;
            }

            var snapshot = await lookup.RunAsync(approve => fixture == null
                ? host!.InspectModelHubAsync(value, approve, ct)
                : fixture.InspectAsync(value, approve, ct));
            if (snapshot == null) return Declined();
            CheckHubRepository(snapshot, value, safe);
            if (!download)
            {
                PrintHubRepository(snapshot);
                return 0;
            }
            var build = snapshot.Builds.SingleOrDefault(item => item.FirstPath == selected);
            if (build == null)
            {
                diagnostics.WriteLine("No exact eligible path in this revision. Use local remote OWNER/REPO and choose a listed first file.");
                return 1;
            }

            var install = new ModelHubReview(screen, profile, safe, HubNames.Manifest(build), "local_download", build);
            var copy = await install.RunAsync(approve => fixture == null
                ? host!.DownloadModelAsync(build, approve, screen, ct)
                : fixture.DownloadAsync(build, approve, screen, ct));
            if (copy == null) return Declined();
            string file = Path.GetFileName(copy.ModelPath);
            if (!ModelFolder.TryManagedName(file, out string digest, out long bytes) ||
                copy.FileBytes != bytes || copy.ModelPath != install.Destination || copy.ModelPath != Path.Join(profile.Home, "models", file) ||
                !build.Split && (bytes != build.Bytes || digest != build.Members[0].Sha256) ||
                !ModelHubScreen.Visible(copy.ModelPath) || !safe(copy.ModelPath))
                throw new InvalidOperationException();
            output.WriteLine($"Staged private model   {Size(bytes)}\n{copy.ModelPath}\nSHA-256   {digest}");
            string homeOption = _args.Has("home") ? " using the same --home option" : "";
            output.WriteLine($"Verify{homeOption} with hermes-dotnet --profile {profile.Name} local verify {file}");
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested)
            {
                diagnostics.WriteLine("Cancelled. Check local list before retrying.");
                return 130;
            }
            diagnostics.WriteLine("Model Hub action stopped. Check the selection, profile, connection and free space. Use local list before retrying.");
            return 1;
        }
        finally
        {
            await lifetime.CancelAsync();
            await watcher;
        }

        int Declined()
        {
            diagnostics.WriteLine("Model Hub action declined.");
            return 0;
        }
    }

    private void PrintHubHits(IReadOnlyList<HubHit> hits, Func<string, bool> safe)
    {
        if (hits.Count > 20 || hits.Any(hit => !HubNames.Repository(hit.Repository) || !safe(hit.Repository) ||
            hit.Downloads < 0 || hit.Likes < 0))
            throw new InvalidDataException();
        output.WriteLine(hits.Count == 0 ? "No public GGUF matches." : "Public GGUF matches   up to 20 results");
        foreach (var hit in hits)
            output.WriteLine(FormattableString.Invariant($"{hit.Repository}   {hit.Downloads:N0} downloads   {hit.Likes:N0} likes"));
        if (hits.Count > 0) output.WriteLine("Use local remote OWNER/REPO to review a repository.");
    }

    private static void CheckHubRepository(HubRepository snapshot, string repository, Func<string, bool> safe)
    {
        if (snapshot.Repository != repository || !HubNames.Commit(snapshot.Commit) || snapshot.Builds.Count > 256)
            throw new InvalidDataException();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var build in snapshot.Builds)
        {
            if (build.Repository != repository || build.Commit != snapshot.Commit || build.Members.Count is < 1 or > 32 ||
                !HubNames.ModelPath(build.FirstPath) || build.Bytes is <= 0 or > (1L << 40) ||
                build.Fit.Length is < 1 or > 512 || !ModelHubScreen.Visible(build.Fit) || !safe(build.Fit) ||
                build.Members.Any(member => !HubNames.Path(member.Path) || !paths.Add(member.Path) ||
                    !safe(member.Path) || member.Bytes <= 0 || !HubNames.Digest(member.Sha256)))
                throw new InvalidDataException();
        }
    }

    private void PrintHubRepository(HubRepository snapshot)
    {
        output.WriteLine($"{snapshot.Repository}\nCommit   {snapshot.Commit}");
        if (snapshot.Builds.Count == 0)
        {
            output.WriteLine("No eligible text-model GGUF files.");
            return;
        }
        output.WriteLine("Memory estimates are approximate. Check third-party licenses and publisher trust.");
        foreach (var build in snapshot.Builds)
        {
            string parts = build.Split ? $"{build.Members.Count} parts" : "1 file";
            output.WriteLine($"{build.FirstPath}   {parts}   {Size(build.Bytes)}\n  {build.Fit}");
        }
        output.WriteLine("Use local download OWNER/REPO PATH.gguf with an exact listed path. The current revision will be checked again.");
    }
}
