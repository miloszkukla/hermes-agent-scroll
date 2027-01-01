using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.Mcp;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private sealed class PickerFixture : McpManager
    {
        internal McpOverview Servers { get; init; } = new(true,
        [
            new("project-notes", true, true, 5, true, false),
            new("reference", false, false, 0, false, false),
            new("archive", false, true, null, false, true)
        ]);
        internal McpToolList Listing { get; init; } = new(
        [
            new("find_notes", true), new("Find_Notes", false),
            new("list_resources", true), new("read_resource", true, "list_resources")
        ], 2);
        internal bool Group { get; init; } = true;
        internal bool Hold { get; init; }
        internal bool Fault { get; init; }
        internal bool Unexpected { get; init; }
        internal bool Recovery { get; init; }
        internal bool Disposed { get; private set; }
        internal int Opens { get; private set; }
        internal int Probes { get; private set; }
        internal int Saves { get; private set; }
        internal int Connections { get; private set; }
        internal string[]? Saved { get; private set; }
        internal bool? Enabled { get; private set; }
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal override string ProfileName => "default";
        internal override McpOverview Inventory => Servers;
        internal override bool GroupEnabled => Group;
        private Func<bool>? _current;
        private McpServerInfo? _first;

        internal Task<McpManager> OpenAsync(string? id, string? workspace, Func<bool> current, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _current = current;
            Opens++;
            Check();
            return Task.FromResult<McpManager>(this);
        }

        private void Check()
        {
            if (_current?.Invoke() != true || Disposed) throw new InvalidOperationException();
        }

        internal override async Task<McpToolList?> ProbeAsync(McpServerInfo server, ApprovalHandler approval, CancellationToken token)
        {
            Check();
            Probes++;
            _first = server;
            if (!ReferenceEquals(server, Servers.Servers[0])) throw new InvalidOperationException();
            var ask = new ApprovalRequest(Unexpected ? "other" : "mcp_connect", "Connect once to inspect the available MCP tools?",
                "Profile   default\nServer   " + server.Name + "\n\nLocal command   fixture-only --stdio\n" +
                "Variable names   NOTES_KEY\n\nA local process has your user privileges. No tool will be called.");
            if (!await approval(ask, token)) return null;
            Check();
            Connections++;
            if (Hold)
            {
                Waiting.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Cancelled.TrySetResult(); }
            }
            if (Fault) throw new IOException("Private startup diagnostic");
            return Listing;
        }

        internal override async Task<bool> SelectToolsAsync(McpServerInfo server, McpToolList probe,
            IReadOnlyList<string> selected, ApprovalHandler approval, CancellationToken token)
        {
            Check();
            if (!ReferenceEquals(server, _first) || !ReferenceEquals(probe, Listing)) throw new InvalidOperationException();
            Saves++;
            var rows = string.Join('\n', probe.Tools.Select(t =>
                $"{(t.Selected ? "On " : "Off")} -> {(selected.Contains(t.Name) ? "On " : "Off")}   {t.Name}"));
            var ask = new ApprovalRequest("mcp_policy", "Save these tool choices for future turns?",
                $"Profile   default\nServer   {server.Name}\n\nKeep only {selected.Count} of {probe.Tools.Count} listed tools.\n" +
                "Before -> After\n" + rows + "\nNew tools stay off.");
            if (!await approval(ask, token)) return false;
            Check();
            Saved = selected.ToArray();
            return true;
        }

        internal override async Task<bool> SetEnabledAsync(McpServerInfo server, bool enabled, ApprovalHandler approval,
            CancellationToken token)
        {
            Check();
            Saves++;
            if (!ReferenceEquals(server, Servers.Servers[enabled ? 1 : 0])) throw new InvalidOperationException();
            var ask = new ApprovalRequest("mcp_policy", "Change this server for future turns?",
                $"Profile   default\nServer   {server.Name}\nState   {(enabled ? "Off -> On" : "On -> Off")}");
            if (!await approval(ask, token)) return false;
            Check();
            if (Recovery) throw new McpPolicyFile.RecoveryNeeded(".mcp-fixture-recovery");
            Enabled = enabled;
            return true;
        }

        public override void Dispose() => Disposed = true;
    }

    private static async Task<(Task Pending, Sheet Picker)> OpenPickerAsync(MainWindow window, PickerFixture? fixture = null)
    {
        if (fixture != null) window.McpOpener = fixture.OpenAsync;
        window.CurrentChat.Draft = "/mcp manage";
        var pending = window.SendAsync();
        var picker = await ModalAsync(window);
        Assert.Equal("MCP servers · Hermes", picker.Title);
        return (pending, picker);
    }

    private static string PickerReview(Sheet sheet)
    {
        Assert.Equal("Cancel", sheet.Cancel.Content);
        Assert.False(sheet.Accept.IsDefault);
        return Assert.Single(sheet.Form.Children.OfType<SelectableTextBlock>()).Text!;
    }

    private static async Task<Sheet> ProbePickerAsync(Sheet picker)
    {
        Click(ButtonNamed(picker, "Inspect tools"));
        return await ChildEditorAsync(picker, "Review MCP connection");
    }

    private static async Task<Button> PickerSubmitAsync(Sheet picker)
    {
        Button? Submit() => picker.Actions.Children.OfType<Button>().FirstOrDefault(b =>
            b.IsVisible && b.Content is string s && s.StartsWith("Review selection", StringComparison.Ordinal));
        await UntilAsync(() => Submit() != null, "Tool selection did not open.");
        picker.UpdateLayout();
        return Submit()!;
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopMcpPickerSeparatesDiscoveryAndSaveAndPreservesTheDraft(bool compact) =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            var fixture = new PickerFixture();
            var original = window.Host.Settings;
            chat.SavedText = "Keep this caption";
            chat.Files.Add(DraftImage);
            if (compact)
            {
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                Frame(window, "mcp-owner-compact");
                Assert.Equal(window.MinWidth, window.Bounds.Width);
            }
            string suffix = compact ? "-compact" : "";
            var (pending, picker) = await OpenPickerAsync(window, fixture);
            Frame(picker, "mcp-servers" + suffix);
            Assert.True(VisibleLabel(picker, "project-notes"));
            Assert.True(VisibleLabel(picker, "Local"));
            Assert.True(VisibleLabel(picker, "HTTP"));
            Assert.True(VisibleLabel(picker, "5 selected"));
            Assert.True(VisibleLabel(picker, "Existing filters"));
            Assert.False(VisibleLabel(picker, "fixture-only"));
            Assert.False(VisibleLabel(picker, "NOTES_KEY"));
            Assert.Equal(0, fixture.Probes);
            var connection = await ProbePickerAsync(picker);
            Frame(connection, "mcp-connection" + suffix);
            Assert.Equal("Connect once", connection.Accept.Content);
            Assert.Contains("fixture-only --stdio", PickerReview(connection));
            Assert.Contains("NOTES_KEY", PickerReview(connection));
            Assert.Equal(0, fixture.Connections);
            Click(connection.Accept);

            var submit = await PickerSubmitAsync(picker);
            var boxes = picker.GetVisualDescendants().OfType<CheckBox>().ToList();
            Assert.Equal(4, boxes.Count);
            Assert.Equal(1, fixture.Connections);
            Assert.Equal(0, fixture.Saves);
            Assert.True(VisibleLabel(picker, "2 previously selected"));
            Assert.True(VisibleLabel(picker, "New tools stay off"));
            Assert.True(boxes[3].IsChecked);
            boxes[2].IsChecked = false;
            Assert.False(boxes[3].IsChecked);
            Assert.False(boxes[3].IsEnabled);
            boxes[2].IsChecked = true;
            Assert.True(boxes[3].IsEnabled);
            Assert.False(boxes[3].IsChecked);
            boxes[1].IsChecked = true;
            boxes[0].IsChecked = false;
            Frame(picker, "mcp-tools" + suffix);
            InWindow(picker, submit);
            InWindow(picker, picker.Cancel);
            Assert.Equal("Review selection (2/4)", submit.Content);
            Click(submit);
            var review = await ChildEditorAsync(picker, "Review MCP changes");
            Frame(review, "mcp-save" + suffix);
            InWindow(review, review.Cancel);
            InWindow(review, review.Accept);
            var details = PickerReview(review);
            Assert.Contains("On  -> Off   find_notes", details);
            Assert.Contains("Off -> On    Find_Notes", details);
            Assert.DoesNotContain("fixture-only", details);
            Assert.Null(fixture.Saved);
            Click(review.Accept);
            await pending.WaitAsync(Token);
            Assert.Equal(new[] { "Find_Notes", "list_resources" }, fixture.Saved);
            Assert.Equal(1, fixture.Saves);
            Assert.Equal(1, fixture.Opens);
            Assert.True(fixture.Disposed);
            Assert.True(chat.IsNotice);
            Assert.Contains("future turns", chat.Warning);
            Assert.Equal("Keep this caption", chat.Draft);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.Equal(original, window.Host.Settings);
            Assert.False(provider.Streaming.Task.IsCompleted);
            Assert.Empty(window.Host.Store.List());
            chat.Files.Clear();
            chat.SavedText = null;
            chat.Draft = "";
        });
}
