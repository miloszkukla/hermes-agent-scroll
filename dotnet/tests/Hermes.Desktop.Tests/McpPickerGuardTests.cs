using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Mcp;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopMcpPickerShowsOnlyTheWritersRecoveryInstructionAfterAnUncertainSave() =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new PickerFixture { Recovery = true };
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            Click(ButtonNamed(picker, "Enable"));
            var ask = await ChildEditorAsync(picker, "Review MCP changes");
            Click(ask.Accept);
            await pending.WaitAsync(Token);
            Assert.Equal(new McpPolicyFile.RecoveryNeeded(".mcp-fixture-recovery").Message, window.CurrentChat.Warning);
            Assert.False(window.CurrentChat.IsNotice);
            Assert.True(fixture.Disposed);
            Assert.Null(fixture.Enabled);
        });

    [AvaloniaFact]
    public Task DesktopMcpPickerPressingEnterAtAFreshConnectionReviewDeclines() =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new PickerFixture();
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            var review = await ProbePickerAsync(picker);
            review.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(review.Cancel.IsFocused);
            review.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            if (review.IsVisible) review.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(0, fixture.Connections);
            Assert.Equal(0, fixture.Saves);
            Assert.True(fixture.Disposed);
        });

    [AvaloniaTheory]
    [InlineData("empty", "No servers configured")]
    [InlineData("global", "MCP is off")]
    [InlineData("group", "MCP tool group is off")]
    public Task DesktopMcpPickerKeepsDisabledAndEmptyProfilesOffline(string state, string expected) =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new PickerFixture
            {
                Servers = new(state != "global", state == "empty" ? [] : [new("example", false, true, null, false, false)]),
                Group = state != "group"
            };
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            Assert.True(VisibleLabel(picker, expected));
            Assert.Empty(picker.Form.GetVisualDescendants().OfType<Button>());
            picker.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await pending.WaitAsync(Token);
            Assert.True(fixture.Disposed);
            Assert.Equal(0, fixture.Probes);
            Assert.Equal(0, fixture.Saves);
            Assert.Empty(window.CurrentChat.Draft);
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaTheory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task DesktopMcpPickerRequiresASingleChoiceToEnableOrDisableWithoutConnecting(bool enable, bool confirm) =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new PickerFixture();
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            var change = ButtonNamed(picker, enable ? "Enable" : "Disable");
            Click(change);
            var ask = await ChildEditorAsync(picker, "Review MCP changes");
            Click(change);
            Assert.Equal(1, fixture.Saves);
            Assert.Null(fixture.Enabled);
            Assert.Contains(enable ? "reference" : "project-notes", PickerReview(ask));
            Assert.Contains(enable ? "Off -> On" : "On -> Off", PickerReview(ask));
            Assert.Equal("Save for profile", ask.Accept.Content);
            Click(confirm ? ask.Accept : ask.Cancel);
            await pending.WaitAsync(Token);
            Assert.Equal(confirm ? enable : (bool?)null, fixture.Enabled);
            Assert.Equal(0, fixture.Probes);
            Assert.True(fixture.Disposed);
            Assert.Contains(confirm ? "saved" : "declined", window.CurrentChat.Warning);
        });

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("unexpected")]
    [InlineData("error")]
    [InlineData("draft")]
    [InlineData("file")]
    public Task DesktopMcpPickerRejectsStaleOrFailedConnectionAndNeverEchoesDiagnostics(string change) =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new PickerFixture { Unexpected = change == "unexpected", Fault = change == "error" };
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            Click(ButtonNamed(picker, "Inspect tools"));
            if (change != "unexpected")
            {
                var confirm = await ChildEditorAsync(picker, "Review MCP connection");
                if (change == "draft") window.CurrentChat.Draft = "A new caption";
                if (change == "file") window.CurrentChat.Files.Add(DraftImage);
                if (confirm.IsVisible) Click(change == "decline" ? confirm.Cancel : confirm.Accept);
            }
            await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal(change == "error" ? 1 : 0, fixture.Connections);
            Assert.Equal(0, fixture.Saves);
            Assert.True(fixture.Disposed);
            if (change == "draft") Assert.Equal("A new caption", window.CurrentChat.Draft);
            if (change == "file") Assert.Same(DraftImage, Assert.Single(window.CurrentChat.Files));
            if (change == "error") Assert.Contains("MCP", window.CurrentChat.Warning);
            Assert.DoesNotContain("Private startup diagnostic", window.CurrentChat.Warning ?? "");
            Assert.Empty(window.Host.Store.List());
            window.CurrentChat.Files.Clear();
            window.CurrentChat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("close")]
    [InlineData("edited")]
    [InlineData("queue")]
    public Task DesktopMcpPickerCancelsAnAdmittedProbeBeforeDisposal(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new PickerFixture { Hold = true };
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            var confirm = await ProbePickerAsync(picker);
            Click(confirm.Accept);
            await fixture.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(fixture.Disposed);
            if (action == "close") Click(picker.Cancel);
            if (action == "edited")
            {
                window.CurrentChat.Draft = "Other draft";
                window.CurrentChat.Draft = "/mcp manage";
            }
            if (action == "queue")
            {
                var id = window.Host.CreateInteractiveChat().Id;
                window.Host.Store.EnqueueInput(id, "Unrelated held input", []);
                window.CurrentChat.LocalQueue = window.Host.Store.QueuedInputs(id);
            }
            await fixture.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(fixture.Disposed);
            Assert.Equal(0, fixture.Saves);
            Assert.False(picker.IsVisible);
            if (action == "close") Assert.False(window.CurrentChat.HasWarning);
            window.CurrentChat.LocalQueue = [];
            window.CurrentChat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("empty")]
    [InlineData("none")]
    [InlineData("decline")]
    [InlineData("stale")]
    public Task DesktopMcpPickerSupportsReviewedEmptySelectionAndRechecksConsent(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var fixture = new PickerFixture
            {
                Listing = new(action == "empty" ? [] : [new("eligible", true)], 1)
            };
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            var connect = await ProbePickerAsync(picker);
            Click(connect.Accept);
            if (action == "empty")
            {
                await UntilAsync(() => VisibleLabel(picker, "No eligible tools"), "Missing empty result.");
                Assert.True(VisibleLabel(picker, "Unavailable selections   1"));
                Assert.Equal(new[] { "Close" }, picker.Actions.Children.OfType<Button>()
                    .Where(b => b.IsVisible).Select(b => b.Content as string));
                Click(picker.Cancel);
                await pending.WaitAsync(Token);
                Assert.Equal(0, fixture.Saves);
                Assert.True(fixture.Disposed);
                return;
            }
            var submit = await PickerSubmitAsync(picker);
            Assert.Single(picker.GetVisualDescendants().OfType<CheckBox>()).IsChecked = false;
            Assert.True(VisibleLabel(picker, "empty selection"));
            Assert.True(VisibleLabel(picker, "1 previously selected name is unavailable"));
            Click(submit);
            var save = await ChildEditorAsync(picker, "Review MCP changes");
            Assert.Contains("Keep only 0 of ", PickerReview(save));
            Click(submit);
            if (action == "stale") window.CurrentChat.Draft = "Other draft";
            if (save.IsVisible) Click(action == "decline" ? save.Cancel : save.Accept);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), Token);
            if (action is "decline" or "stale") Assert.Null(fixture.Saved);
            else Assert.Empty(Assert.IsType<string[]>(fixture.Saved));
            if (action == "stale") Assert.Equal("Other draft", window.CurrentChat.Draft);
            Assert.True(fixture.Disposed);
            Assert.Equal(1, fixture.Saves);
            window.CurrentChat.Draft = "";
        });

    [AvaloniaFact]
    public Task DesktopMcpPickerLongNamesStayReviewableOnASmallWindow() =>
        WithWindowAsync(async (window, _) =>
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var alias = new string('A', 256);
            var names = Enumerable.Range(1, 96).Select(i => new McpToolInfo(new string('t', 254) + i.ToString("D2"), true)).ToArray();
            var fixture = new PickerFixture
            {
                Servers = new(true, [new(alias, true, true, null, false, false)]),
                Listing = new(names, 0)
            };
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            Assert.True(VisibleLabel(picker, alias));
            var connect = await ProbePickerAsync(picker);
            Assert.Contains(alias, PickerReview(connect));
            Click(connect.Accept);
            var submit = await PickerSubmitAsync(picker);
            Assert.True(VisibleLabel(picker, names[^1].Name));
            Click(submit);
            var review = await ChildEditorAsync(picker, "Review MCP changes");
            var details = PickerReview(review);
            Assert.All(names, row => Assert.Contains(row.Name, details));
            var viewer = review.Form.GetVisualAncestors().OfType<ScrollViewer>().First();
            viewer.ScrollToEnd();
            Frame(review, "mcp-review-end-compact");
            Assert.True(viewer.Offset.Y > 0);
            Assert.True(viewer.Viewport.Height + viewer.Offset.Y >= viewer.Extent.Height - 1);
            Assert.True(viewer.Viewport.Width >= viewer.Extent.Width - 1);
            InWindow(review, review.Cancel);
            InWindow(review, review.Accept);
            Click(review.Cancel);
            await pending.WaitAsync(Token);
            Assert.Null(fixture.Saved);
        });
}
