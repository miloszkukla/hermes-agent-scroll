using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.LocalModels;
using Hermes.LocalModels.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private const string HubName = "demo/Field-Notes-GGUF";
    private const string HubInput = "Keyword or owner/repository";
    private const string HubQuery = "field notes";
    private const string HubWarning = "Allow extra memory beyond the weights.";
    private static readonly string HubCommit = new('c', 40);

    private sealed class FixtureHub(AgentHost host)
    {
        internal readonly List<string> Calls = [];
        internal readonly List<string> Approved = [];
        internal readonly TaskCompletionSource Streaming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseTransfer { get; set; }
        internal bool Fault { get; set; }
        internal bool UnexpectedReview { get; set; }
        internal bool LargeSplit { get; set; }
        internal int Count { get; set; } = 2;
        internal HubRepository? Inspected { get; private set; }
        internal HubBuild? Requested { get; private set; }
        internal MainWindow.HubActions Actions => new(SearchAsync, InspectAsync, DownloadAsync);

        private async Task<bool> ReviewAsync(string tool, string details, ApprovalHandler approval, CancellationToken token)
        {
            Calls.Add(tool);
            var request = new ApprovalRequest(UnexpectedReview ? "other" : tool, "Check the selected operation", details);
            if (!await approval(request, token)) return false;
            Approved.Add(tool);
            return true;
        }

        private async Task<IReadOnlyList<HubHit>?> SearchAsync(string query, ApprovalHandler approval, CancellationToken token)
        {
            if (!await ReviewAsync("local_hub_search", "Anonymous public search\nKeyword   " + query, approval, token)) return null;
            if (Fault) throw new IOException("Private transport details");
            return [new HubHit(HubName, 510, 34), new HubHit("example/Other-GGUF", 42, 3)];
        }

        private async Task<HubRepository?> InspectAsync(string name, ApprovalHandler approval, CancellationToken token)
        {
            if (!await ReviewAsync("local_hub_inspect", "Read public model metadata\nRepository   " + name, approval, token)) return null;
            var builds = new List<HubBuild>();
            for (int i = 0; i < Count; i++)
            {
                bool split = i == 1;
                byte[][] content = split ? GgufFixture.Split() : [GgufFixture.Model(name: "Field Notes")];
                var parts = content.Select((bytes, index) => new HubMember(
                    split ? $"weights/field-notes-Q5-0000{index + 1}-of-00002.gguf" : $"field-notes-Q4-{i}.gguf",
                    bytes.LongLength, ModelDigest(bytes)));
                if (split && LargeSplit)
                    parts = Enumerable.Range(1, 32).Select(n => new HubMember(
                        $"{new string('f', 160)}/{new string('x', 130)}-{n:D5}-of-00032.gguf", 1L << 28, ModelDigest([(byte)n])));
                builds.Add(new HubBuild(name, HubCommit, split ? "Field Notes · Q5" : $"Field Notes · Q4 · {i}", parts, HubWarning));
            }
            return Inspected = new HubRepository(name, HubCommit, builds);
        }

        private async Task<StagedModel?> DownloadAsync(HubBuild build, ApprovalHandler approval,
            IProgress<ModelStageProgress> progress, CancellationToken token)
        {
            Requested = build;
            string detail = $"Repository   {build.Repository}\nCommit   {build.Commit}\nDestination   Profile copies\n" +
                string.Join("\n", build.Members.Select(part => $"{part.Path}\n{part.Bytes:N0} bytes\nSHA-256   {part.Sha256}")) +
                "\nVerify the publisher and license. Launch is separate.";
            if (!await ReviewAsync("local_download", detail, approval, token)) return null;
            if (PauseTransfer)
            {
                for (int i = 0; i <= 8000; i++) progress.Report(new ModelStageProgress("Downloading", i, 10000));
                Streaming.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Cancelled.TrySetResult(); }
            }
            if (Fault) throw new IOException("Private transport details");
            byte[] data = build.Split ? GgufFixture.Combined() : GgufFixture.Model(name: "Field Notes");
            if (build.Split && !await ReviewAsync("local_merge",
                detail + "\nFinal SHA-256   " + ModelDigest(data), approval, token)) return null;
            var file = Path.Combine(host.Profile.Root, "synthetic.gguf");
            await File.WriteAllBytesAsync(file, data, token);
            return await host.StageModelAsync(file, (_, _) => Task.FromResult(true), token);
        }
    }

    private static async Task<(Task Opening, Sheet Setup, Sheet Library)> OpenHubLibraryAsync(
        MainWindow window, FixtureHub fixture)
    {
        window.ModelHubActions = fixture.Actions;
        var opening = window.ManageLocalModelAsync();
        var setup = await ModalAsync(window);
        SetupInput(setup, "Absolute path to a GGUF file").Text = "previous-selection.gguf";
        Click(ButtonNamed(setup, "Model library…"));
        var library = await ChildEditorAsync(setup, "Model library");
        return (opening, setup, library);
    }

    private static bool HubShowsButton(Sheet hub, string caption) => hub.GetVisualDescendants()
        .OfType<Button>().Any(button => button.IsEffectivelyVisible && button.Content as string == caption);

    private static async Task<Sheet> OpenHubAsync(Sheet library)
    {
        Click(ButtonNamed(library, "Hugging Face…"));
        return await ChildEditorAsync(library, "Hugging Face");
    }

    private static async Task InspectHubAsync(Sheet hub, bool direct = true)
    {
        if (direct) SetupInput(hub, HubInput).Text = HubName;
        Click(ButtonNamed(hub, direct ? "Inspect repository" : "Inspect"));
        var review = await ChildEditorAsync(hub, "Review repository lookup");
        Assert.Contains(HubName, Assert.Single(review.Form.Children.OfType<SelectableTextBlock>()).Text);
        Click(review.Accept);
        await UntilAsync(() => HubShowsButton(hub, "View files"), "No public model builds appeared.");
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopModelHubReviewsEachRequestAndPublishesOnlyTheSelectedBuild(bool compact) =>
        WithWindowAsync(async (window, provider) =>
        {
            if (compact)
            {
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                Frame(window, "hub-owner-compact");
                Assert.Equal(window.MinWidth, window.Bounds.Width);
                Assert.Equal(window.MinHeight, window.Bounds.Height);
            }
            string suffix = compact ? "-compact" : "";
            var fixture = new FixtureHub(window.Host);
            var settings = window.Host.Settings;
            window.CurrentChat.Draft = "Keep my attached note";
            window.CurrentChat.Files.Add(new ChatAttachment("note.md", "text/plain", "eA=="));
            var (opening, setup, library) = await OpenHubLibraryAsync(window, fixture);
            Assert.True(VisibleLabel(library, "Offline catalog"));
            var hub = await OpenHubAsync(library);
            Assert.Contains("Keyword", SetupInput(hub, HubInput).PlaceholderText);
            if (!compact)
            {
                SetupInput(hub, HubInput).Text = HubQuery;
                SetupInput(hub, HubInput).Focus();
                hub.UpdateLayout();
                Assert.Empty(fixture.Calls);
                Click(ButtonNamed(hub, "Search"));
                var search = await ChildEditorAsync(hub, "Review online search");
                Assert.Contains(HubQuery, Assert.Single(search.Form.Children.OfType<SelectableTextBlock>()).Text);
                Assert.Empty(fixture.Approved);
                Click(search.Accept);
                await UntilAsync(() => HubShowsButton(hub, "Inspect"), "No search results appeared.");
                Assert.Equal(new[] { "local_hub_search" }, fixture.Approved);
                Frame(hub, "hub-results");
            }
            await InspectHubAsync(hub, direct: compact);
            Frame(hub, "hub-builds" + suffix);
            Assert.True(VisibleLabel(hub, HubWarning));
            Assert.True(VisibleLabel(hub, HubCommit));
            Assert.False(HubShowsButton(hub, "Review download"));
            var build = fixture.Inspected!.Builds[compact ? 0 : 1];
            Click(ButtonNamed(hub, "View files", compact ? 0 : 1));
            Assert.Null(fixture.Requested);
            Assert.Empty(await window.Host.ListStagedModelsAsync(Token));
            foreach (var member in build.Members)
            {
                Assert.True(VisibleLabel(hub, member.Path));
                Assert.True(VisibleLabel(hub, member.Sha256));
            }
            Frame(hub, "hub-files" + suffix);
            Click(ButtonNamed(hub, "Review download"));
            var download = await ChildEditorAsync(hub, "Review GGUF download");
            Assert.Same(build, fixture.Requested);
            Assert.Equal("Deny", download.Cancel.Content);
            Assert.True(download.Cancel.IsEffectivelyVisible && download.Accept.IsEffectivelyVisible);
            Assert.True(download.Bounds.Width <= window.Bounds.Width);
            Assert.True(download.Bounds.Height <= window.Bounds.Height);
            var body = Assert.Single(download.Form.Children.OfType<SelectableTextBlock>()).Text;
            Assert.Contains(HubCommit, body);
            Assert.Contains("Destination", body);
            foreach (var member in build.Members)
            {
                Assert.Contains(member.Path, body);
                Assert.Contains(member.Sha256, body);
            }
            Frame(download, "hub-review" + suffix);
            Assert.DoesNotContain("local_download", fixture.Approved);
            Click(download.Accept);
            if (build.Split)
            {
                var final = await ChildEditorAsync(hub, "Review GGUF assembly");
                Assert.True(VisibleLabel(final, ModelDigest(GgufFixture.Combined())));
                Assert.Empty(await window.Host.ListStagedModelsAsync(Token));
                Click(final.Accept);
            }
            await UntilAsync(() => !hub.IsVisible && VisibleLabel(library, "Saved to this profile"), "The profile library was not refreshed.");
            Assert.Single(await window.Host.ListStagedModelsAsync(Token));
            Assert.True(HubShowsButton(library, "Verify copy"));
            Assert.True(HubShowsButton(library, "Use file"));
            Assert.Equal(compact
                ? new[] { "local_hub_inspect", "local_download" }
                : new[] { "local_hub_search", "local_hub_inspect", "local_download", "local_merge" }, fixture.Approved);
            Click(library.Cancel);
            Assert.Equal("previous-selection.gguf", SetupInput(setup, "Absolute path to a GGUF file").Text);
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
            Assert.Equal(settings, window.Host.Settings);
            Assert.Equal("Keep my attached note", window.CurrentChat.Draft);
            Assert.Single(window.CurrentChat.Files);
            window.CurrentChat.Files.Clear();
            Assert.Empty(window.Host.Store.List());
            Assert.False(provider.Streaming.Task.IsCompleted);
        });
}
