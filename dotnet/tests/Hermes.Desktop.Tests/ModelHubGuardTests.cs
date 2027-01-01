using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopModelHubCatalogPrefillAndInputChangesDoNotRequestOrKeepASelection() =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new FixtureHub(window.Host) { Count = 14 };
            var (opening, setup, library) = await OpenHubLibraryAsync(window, fixture);
            window.CurrentChat.Busy = true;
            Click(ButtonNamed(library, "Hugging Face…"));
            Assert.Empty(library.OwnedWindows);
            Assert.True(library.Error.IsVisible);
            window.CurrentChat.Busy = false;
            Click(ButtonNamed(library, "Find online…"));
            var hub = await ChildEditorAsync(library, "Hugging Face");
            var input = SetupInput(hub, HubInput);
            Assert.Contains("/", input.Text);
            Assert.Empty(fixture.Calls);
            foreach (string value in new[] { "https://invalid.example", "a/../secret", "a/b/c", "hf_private", " key " })
            {
                input.Text = value;
                Click(ButtonNamed(hub, "Inspect repository"));
                Assert.True(hub.Error.IsVisible);
                Click(ButtonNamed(hub, "Search"));
                Assert.True(hub.Error.IsVisible);
            }
            window.Host.Pause.Engage("synthetic");
            input.Text = HubName;
            Click(ButtonNamed(hub, "Inspect repository"));
            Assert.Contains("Resume", hub.Error.Text);
            window.Host.Pause.Resume();
            Assert.Empty(fixture.Calls);
            await InspectHubAsync(hub);
            var firstChoice = ButtonNamed(hub, "View files");
            Click(ButtonNamed(hub, "Next"));
            Assert.True(VisibleLabel(hub, "Page 2 of 2"));
            Click(firstChoice);
            Assert.False(HubShowsButton(hub, "Review download"));
            var lastChoice = ButtonNamed(hub, "View files", 1);
            Click(lastChoice);
            Assert.True(VisibleLabel(hub, fixture.Inspected!.Builds.Last().FirstPath));
            var download = ButtonNamed(hub, "Review download");
            input.Text = "another/project";
            input.Text = HubName;
            Click(lastChoice);
            Click(download);
            Assert.False(HubShowsButton(hub, "Review download"));
            Assert.Null(fixture.Requested);
            Assert.Equal(new[] { "local_hub_inspect" }, fixture.Calls);
            Click(hub.Cancel);
            await UntilAsync(() => !hub.IsVisible, "Closing kept the browser open.");
            var fresh = await OpenHubAsync(library);
            Assert.False(HubShowsButton(fresh, "Review download"));
            Assert.True(string.IsNullOrEmpty(SetupInput(fresh, HubInput).Text));
            Click(fresh.Cancel);
            Click(library.Cancel);
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
        });

    [AvaloniaTheory]
    [InlineData("search")]
    [InlineData("inspect")]
    [InlineData("unknown")]
    [InlineData("changed")]
    [InlineData("fault")]
    public Task DesktopModelHubMetadataReviewIsOperationScopedAndHidesTransportDetails(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new FixtureHub(window.Host) { Fault = action == "fault", UnexpectedReview = action == "unknown" };
            var (opening, setup, library) = await OpenHubLibraryAsync(window, fixture);
            var hub = await OpenHubAsync(library);
            var input = SetupInput(hub, HubInput);
            input.Text = action == "inspect" ? HubName : HubQuery;
            Click(ButtonNamed(hub, action == "inspect" ? "Inspect repository" : "Search"));
            if (action != "unknown")
            {
                var review = await ChildEditorAsync(hub, action == "inspect" ? "Review repository lookup" : "Review online search");
                Assert.Equal("Deny", review.Cancel.Content);
                Assert.False(review.Accept.IsDefault);
                if (action == "changed")
                {
                    input.Text = "other";
                    input.Text = HubQuery;
                    if (review.IsVisible) Click(review.Accept);
                }
                else Click(action == "fault" ? review.Accept : review.Cancel);
            }
            await UntilAsync(() => input.IsEffectivelyVisible, "Review did not end.");
            if (action == "fault")
            {
                Assert.Single(fixture.Approved);
                Assert.True(hub.Error.IsVisible);
                Assert.DoesNotContain("Private transport details", hub.Error.Text);
            }
            else Assert.Empty(fixture.Approved);
            Assert.Single(fixture.Calls);
            Assert.False(HubShowsButton(hub, "View files"));
            Assert.False(HubShowsButton(hub, "Inspect"));
            Click(hub.Cancel);
            Click(library.Cancel);
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
        });

    [AvaloniaTheory]
    [InlineData("deny")]
    [InlineData("deny-assembly")]
    [InlineData("cancel")]
    [InlineData("pause")]
    [InlineData("fault")]
    [InlineData("changed")]
    public Task DesktopModelHubDownloadFailureCancellationOrDeclineLeavesLibraryAndDraftAlone(string action) =>
        WithWindowAsync(async (window, provider) =>
        {
            var fixture = new FixtureHub(window.Host)
            {
                PauseTransfer = action == "cancel", Fault = action == "fault", LargeSplit = action == "deny"
            };
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(window.MinWidth, window.Bounds.Width);
            window.CurrentChat.Draft = "Continue this later";
            var (opening, setup, library) = await OpenHubLibraryAsync(window, fixture);
            var hub = await OpenHubAsync(library);
            await InspectHubAsync(hub);
            Click(ButtonNamed(hub, "View files", 1));
            Click(ButtonNamed(hub, "Review download"));
            var review = await ChildEditorAsync(hub, "Review GGUF download");
            if (action == "deny")
            {
                string? details = Assert.Single(review.Form.Children.OfType<SelectableTextBlock>()).Text;
                var members = fixture.Requested!.Members;
                Assert.Equal(32, members.Count);
                foreach (var member in members)
                {
                    Assert.Contains(member.Path, details);
                    Assert.Contains(member.Sha256, details);
                }
                Assert.True(VisibleLabel(review, "Launch is separate"));
                var viewer = review.Form.GetVisualAncestors().OfType<ScrollViewer>().First();
                viewer.ScrollToEnd();
                Frame(review, "hub-manifest-end-compact");
                Assert.True(viewer.Offset.Y > 0);
                Assert.True(viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - 1);
                InWindow(review, review.Cancel);
                InWindow(review, review.Accept);
            }
            if (action == "pause") window.Host.Pause.Engage("synthetic");
            if (action == "changed") SetupInput(hub, HubInput).Text = "other/repository";
            if (review.IsVisible) Click(action == "deny" ? review.Cancel : review.Accept);
            if (action == "deny-assembly")
            {
                var assembly = await ChildEditorAsync(hub, "Review GGUF assembly");
                Assert.Equal("Deny", assembly.Cancel.Content);
                Click(assembly.Cancel);
            }
            if (action == "cancel")
            {
                await fixture.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                await UntilAsync(() => VisibleLabel(hub, "80%"), "No progress from the active download.");
                Frame(hub, "hub-transfer-compact");
                InWindow(hub, hub.Cancel);
                Click(hub.Cancel);
                await fixture.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }
            else
            {
                await UntilAsync(() => HubShowsButton(hub, "Search"), "The transfer did not return to the browser.");
                if (action == "fault")
                {
                    Assert.True(hub.Error.IsVisible);
                    Assert.DoesNotContain("Private transport details", hub.Error.Text);
                }
                if (action is "deny" or "pause" or "changed")
                    Assert.DoesNotContain("local_download", fixture.Approved);
                if (action == "deny-assembly") Assert.DoesNotContain("local_merge", fixture.Approved);
                if (action == "changed") Assert.False(HubShowsButton(hub, "Review download"));
                Click(hub.Cancel);
            }
            if (action == "pause") window.Host.Pause.Resume();
            Click(library.Cancel);
            Assert.Equal("previous-selection.gguf", SetupInput(setup, "Absolute path to a GGUF file").Text);
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
            Assert.Empty(await window.Host.ListStagedModelsAsync(Token));
            Assert.Equal("Continue this later", window.CurrentChat.Draft);
            Assert.False(provider.Streaming.Task.IsCompleted);
            Assert.Empty(window.Host.Store.List());
        });
}
