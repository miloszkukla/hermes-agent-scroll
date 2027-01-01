using Avalonia.Automation;
using Avalonia.Controls;
using Hermes.Application;
using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // One window's synthetic tests can replace these operations. There is no URL or credential input.
    internal sealed record HubActions(
        Func<string, ApprovalHandler, CancellationToken, Task<IReadOnlyList<HubHit>?>> Search,
        Func<string, ApprovalHandler, CancellationToken, Task<HubRepository?>> Inspect,
        Func<HubBuild, ApprovalHandler, IProgress<ModelStageProgress>, CancellationToken, Task<StagedModel?>> Download);

    internal HubActions? ModelHubActions { get; set; }
    private enum HubAction { Search, Inspect, Download }

    private async Task<bool> BrowseModelHubAsync(Sheet owner, AgentHost host, string? repository, Func<bool> current,
        CancellationToken token)
    {
        var client = ModelHubActions ?? new(host.SearchModelHubAsync, host.InspectModelHubAsync, host.DownloadModelAsync);
        var sheet = new Sheet("Hugging Face", null, 766, 686);
        var source = _current;
        var sourceId = source.Id;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationTokenSource? active = null;
        HubBuild? selected = null;
        Task? work = null;
        int revision = 0;
        var input = Ui.Input(repository, "Keyword or owner/repository");
        var controls = new StackPanel { Spacing = 12 };
        var results = new StackPanel { Spacing = 10 };
        var heading = Ui.Label(host.Profile.Name + "  ·  Online GGUF models", "section");
        var hint = Ui.Label("Search sends a keyword. Inspect sends a public repository name. You review each request before it goes online.", "muted");
        var progress = new StackPanel { Spacing = 14, IsVisible = false };
        var download = new Button { Content = "Review download", Classes = { "primary" }, IsVisible = false };
        download.Click += (_, _) => Begin(HubAction.Download);
        var search = Ui.Button("Search", (_, _) => Begin(HubAction.Search), "outline");
        var inspect = Ui.Button("Inspect repository", (_, _) => Begin(HubAction.Inspect), "outline");
        sheet.Actions.Children.Add(download);
        controls.Children.Add(heading);
        controls.Children.Add(Ui.Columns(input, Ui.Row(search, inspect), "*,Auto"));
        controls.Children.Add(hint);
        controls.Children.Add(results);
        sheet.Form.Children.Add(controls);
        sheet.Form.Children.Add(progress);
        input.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            Clear();
            active?.Cancel();
        };
        sheet.Closed += (_, _) => { Clear(); lifetime.Cancel(); input.Text = ""; };
        try { return await sheet.OpenAsync(owner, input, token, this); }
        finally
        {
            await lifetime.CancelAsync();
            if (work != null) await work;
        }

        bool Current() => current() && sheet.IsVisible && !lifetime.IsCancellationRequested &&
            source.Id == sourceId && !source.Submitting && CanManageProfile(source, host);

        void Clear()
        {
            revision++;
            selected = null;
            results.Children.Clear();
            heading.IsVisible = hint.IsVisible = true;
            download.IsVisible = false;
            sheet.Error.IsVisible = false;
        }

        void Fail(string message)
        {
            if (sheet.IsVisible) sheet.Fail(new InvalidOperationException(message));
        }

        void Begin(HubAction action)
        {
            if (active != null || !Current()) return;
            string value = input.Text ?? "";
            if (action != HubAction.Download) Clear();
            else if (selected == null || selected.Repository != value) return;
            bool searching = action == HubAction.Search;
            if (!(searching ? HubNames.Query(value) : HubNames.Repository(value)) || host.RedactCredentials(value) != value)
            {
                Fail(searching ? "Enter a public keyword of 2–80 characters without credentials or links." :
                    "Enter a public owner/repository name without a URL, revision or credentials.");
                input.Focus();
                return;
            }
            if (host.Pause.IsPaused) { Fail("Resume new work on this device to use the online catalog."); return; }
            work = ExecuteAsync(action, value, revision, selected);
        }

        async Task ExecuteAsync(HubAction action, string value, int generation, HubBuild? build)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var ct = cancel.Token;
            active = cancel;
            int approved = 0;
            int offered = 0;
            bool Valid() => active == cancel && !ct.IsCancellationRequested && Current() && value == input.Text &&
                revision == generation && selected == build;
            sheet.Error.IsVisible = false;
            controls.IsVisible = download.IsVisible = false;
            sheet.Cancel.Content = "Cancel";
            using var sample = new ModelFileProgress();
            progress.Children.Add(Ui.Label(action switch
            {
                HubAction.Search => "Search public metadata",
                HubAction.Inspect => "Inspect public files",
                _ => "Save a verified profile copy"
            }, "section"));
            progress.Children.Add(ModelDetails(value));
            progress.Children.Add(sample.View);
            progress.IsVisible = true;
            sample.Start("Waiting for review…");
            try
            {
                if (action == HubAction.Search)
                {
                    var hits = await Task.Run(() => client.Search(value, Review, ct), ct);
                    if (Valid() && hits != null && approved == 1) ShowHits(hits);
                }
                else if (action == HubAction.Inspect)
                {
                    var info = await Task.Run(() => client.Inspect(value, Review, ct), ct);
                    if (Valid() && info?.Repository == value && approved == 1) ShowBuilds(info);
                }
                else if (build != null)
                {
                    var copy = await Task.Run(() => client.Download(build, Review, sample, ct), ct);
                    if (Valid() && copy != null && approved == (build.Split ? 2 : 1)) sheet.Close(true);
                }
            }
            catch (PlatformNotSupportedException) when (build?.Split == true)
            {
                if (Valid()) Fail("This system cannot download split builds privately. Use Assemble parts for files you already have.");
            }
            catch (Exception)
            {
                if (Valid())
                    Fail(host.Pause.IsPaused ? "New work is paused. Resume it before trying again." :
                        action == HubAction.Download
                            ? "The copy could not be verified and saved. Check free space and inspect the repository again."
                            : "Couldn’t load public GGUF metadata. Check the name, connection and public access.");
            }
            finally
            {
                active = null;
                progress.IsVisible = false;
                progress.Children.Clear();
                sheet.Cancel.Content = "Close";
                controls.IsVisible = true;
                download.IsVisible = selected != null;
            }

            async Task<bool> Review(ApprovalRequest request, CancellationToken reviewToken)
            {
                using var reviewLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, reviewToken);
                var stop = reviewLifetime.Token;
                return await OnDispatcherAsync(async () =>
                {
                    if (!Valid() || stop.IsCancellationRequested || host.Pause.IsPaused || offered != approved) return false;
                    offered++;
                    var expected = (action, approved) switch
                    {
                        (HubAction.Search, 0) => ("local_hub_search", "Review online search", "Search"),
                        (HubAction.Inspect, 0) => ("local_hub_inspect", "Review repository lookup", "Inspect"),
                        (HubAction.Download, 0) => ("local_download", "Review GGUF download", "Download"),
                        (HubAction.Download, 1) when build?.Split == true => ("local_merge", "Review GGUF assembly", "Assemble copy"),
                        _ => default
                    };
                    if (expected.Item1 == null || expected.Item1 != request.ToolName) return false;
                    var review = new Sheet(expected.Item2, expected.Item3, 755, 720);
                    review.Cancel.Content = "Deny";
                    review.Form.Children.Add(Ui.Label(request.Description, "section"));
                    review.Form.Children.Add(ModelDetails(request.Details));
                    bool granted = await review.OpenAsync(sheet, review.Cancel, stop, this) &&
                        Valid() && !stop.IsCancellationRequested && !host.Pause.IsPaused;
                    if (granted)
                    {
                        approved++;
                        sample.Stop();
                        sample.Start(action != HubAction.Download ? "Reading public metadata…" :
                            approved == 1 ? "Checking and downloading model files…" : "Assembling the verified copy…");
                    }
                    return granted;
                }, stop);
            }
        }

        void ShowHits(IReadOnlyList<HubHit> hits)
        {
            if (hits.Count == 0) { results.Children.Add(Ui.Label("No public GGUF repositories matched.")); return; }
            results.Children.Add(Ui.Label("Public repositories  ·  Up to 20 results", "section"));
            int generation = revision;
            foreach (var hit in hits)
            {
                var labels = new StackPanel { Spacing = 4 };
                labels.Children.Add(Ui.Label(hit.Repository));
                labels.Children.Add(Ui.Label($"{hit.Downloads:N0} downloads  ·  {hit.Likes:N0} likes", "muted"));
                var lookup = Ui.Button("Inspect", (_, _) =>
                {
                    if (generation != revision || active != null || !Current()) return;
                    input.Text = hit.Repository;
                    Begin(HubAction.Inspect);
                }, "outline");
                AutomationProperties.SetName(lookup, "Inspect " + hit.Repository);
                results.Children.Add(Ui.Columns(labels, lookup, "*,Auto"));
            }
        }

        void ShowBuilds(HubRepository info, int page = 0)
        {
            Clear();
            hint.IsVisible = false;
            results.Children.Add(ModelDetails("Commit   " + info.Commit));
            if (info.Builds.Count == 0) { results.Children.Add(Ui.Label("No eligible text-model GGUF files.")); return; }
            results.Children.Add(Ui.Label("RAM estimates use file size plus 4 GiB. Check the publisher and license before choosing a third-party model.", "muted"));
            const int perPage = 12;
            int generation = revision;
            bool CanSelect() => generation == revision && active == null && Current() && input.Text == info.Repository;
            if (info.Builds.Count > perPage)
            {
                var previous = Ui.Button("Previous", (_, _) => { if (CanSelect() && page > 0) ShowBuilds(info, page - 1); }, "outline");
                var next = Ui.Button("Next", (_, _) => { if (CanSelect() && (page + 1) * perPage < info.Builds.Count) ShowBuilds(info, page + 1); }, "outline");
                previous.IsEnabled = page > 0;
                next.IsEnabled = (page + 1) * perPage < info.Builds.Count;
                results.Children.Add(Ui.Row(previous, next, Ui.Label($"Page {page + 1} of {(info.Builds.Count + perPage - 1) / perPage}")));
            }
            foreach (var build in info.Builds.Skip(page * perPage).Take(perPage))
            {
                var summary = new StackPanel { Spacing = 4 };
                summary.Children.Add(Ui.Label(build.Label, "section"));
                summary.Children.Add(ModelDetails(build.FirstPath));
                summary.Children.Add(Ui.Label(Estimate(build), "muted"));
                var choose = Ui.Button("View files", (_, _) =>
                {
                    if (CanSelect() && build.Repository == info.Repository && build.Commit == info.Commit)
                        ShowFiles(info, page, build);
                }, "outline");
                AutomationProperties.SetName(choose, "View files for " + build.FirstPath);
                results.Children.Add(Ui.Columns(summary, choose, "*,Auto"));
            }
        }

        void ShowFiles(HubRepository info, int page, HubBuild build)
        {
            Clear();
            heading.IsVisible = hint.IsVisible = false;
            selected = build;
            int generation = revision;
            var back = Ui.Button("All builds", (_, _) =>
            {
                if (generation == revision && active == null && Current()) ShowBuilds(info, page);
            }, "outline");
            results.Children.Add(Ui.Columns(Ui.Label(build.Label, "section"), back, "*,Auto"));
            results.Children.Add(Ui.Label(Estimate(build)));
            results.Children.Add(ModelDetails("Repository   " + build.Repository + "\nCommit   " + build.Commit));
            results.Children.Add(Ui.Label("Check the publisher and license. These SHA-256 values come from the publisher. " +
                (build.Split ? "Assembly needs a second review. " : "") + "Downloading never starts a model.", "muted"));
            for (int i = 0; i < build.Members.Count; i++)
            {
                var member = build.Members[i];
                results.Children.Add(ModelDetails($"File {i + 1} of {build.Members.Count}   {member.Path}\n" +
                    $"{member.Bytes:N0} bytes\nSHA-256   {member.Sha256}"));
            }
            download.IsVisible = true;
            input.BringIntoView();
        }

        static string Estimate(HubBuild build) =>
            $"{Size(build.Bytes)}  ·  {(build.Split ? Ui.Quantity(build.Members.Count, "part") : "1 file")}  ·  {build.Fit}";
    }
}
