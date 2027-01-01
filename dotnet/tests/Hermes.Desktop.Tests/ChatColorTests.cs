using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Desktop.Views;
using Hermes.Storage;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<Sheet> ChatColorPickerAsync(MainWindow window, string id)
    {
        List<(string Label, Action Invoke)> actions = [];
        window.AddColorAction(actions, window.Host.Store.Get(id)!);
        actions.Single(action => action.Label == "Chat color").Invoke();
        var editor = await ModalAsync(window);
        Assert.Equal("Chat color · Hermes", editor.Title);
        return editor;
    }

    private static RadioButton ColorOption(Sheet sheet, string label)
    {
        sheet.UpdateLayout();
        var options = sheet.Form.GetVisualDescendants().OfType<RadioButton>().ToArray();
        Assert.Equal(13, options.Length);
        return Assert.Single(options, option => AutomationProperties.GetName(option) == label);
    }

    private static ChatRow? ColorRow(MainWindow window, string id) =>
        window.Recent.Items.OfType<ChatRow>().Concat(window.Pinned.Items.OfType<ChatRow>()).FirstOrDefault(row => row.Id == id);

    private static bool HasColorTab(MainWindow window, string description) =>
        window.Tabs.GetVisualDescendants().OfType<Button>().Any(item => AutomationProperties.GetName(item) == description);

    private static void AssertColorMark(MainWindow window, ListBox list, string id)
    {
        var row = ColorRow(window, id)!;
        var container = Assert.IsType<ListBoxItem>(list.ContainerFromItem(row));
        var mark = Assert.Single(container.GetVisualDescendants().OfType<Border>(),
            item => item.Background == row.ColorBrush && item.IsEffectivelyVisible);
        var activity = Assert.Single(container.GetVisualDescendants().OfType<Ellipse>(), item => item.IsEffectivelyVisible);
        InWindow(window, mark);
        Assert.False(mark.IsHitTestVisible);
        var offset = mark.TranslatePoint(default, container)!.Value.X;
        Assert.True(offset >= 0);
        Assert.True(offset + mark.Bounds.Width < activity.TranslatePoint(default, container)!.Value.X);
    }

    [AvaloniaFact]
    public Task ChatColorsPreserveProviderReviewDraftQueueAndOwnership() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = host.CreateChat("Building the prototype");
        var shared = host.Store.Create("Shared chat", apiManaged: true);
        host.Store.AppendBatch(chat.Id, [new("user", "A note"), new("assistant", "Saved")]);
        var pending = host.Store.EnqueueInput(chat.Id, "Held message", []);
        host.Configure(host.Settings with { BaseUrl = "https://changed.example.invalid" });
        await window.OpenAsync(chat.Id);
        var settings = host.Settings;
        var current = window.CurrentChat;
        Assert.True(current.NeedsProviderReview);
        current.Draft = "Continue this later";
        var file = new ChatAttachment("notes.md", "text/plain", "SGVsbG8=");
        current.Files.Add(file);
        List<(string, Action)> actions = [];
        window.AddColorAction(actions, shared);
        Assert.Empty(actions);
        var sheet = await ChatColorPickerAsync(window, chat.Id);
        ColorOption(sheet, "Violet").IsChecked = true;
        Click(sheet.Cancel);
        Assert.Null(host.Store.ChatColors([chat.Id])[chat.Id].Choice);
        sheet = await ChatColorPickerAsync(window, chat.Id);
        ColorOption(sheet, "Azure").IsChecked = true;
        Frame(sheet, "chat-color-picker");
        Click(sheet.Accept);
        await UntilAsync(() => ColorRow(window, chat.Id)?.Tint?.Swatch == ChatColor.Azure, "Color was not applied.");
        var row = ColorRow(window, chat.Id)!;
        Assert.True(row.Active);
        Assert.Contains("Chat color · Azure", row.AccessibleName);
        Assert.Equal(Color.Parse("#4B94DD"), Assert.IsAssignableFrom<ISolidColorBrush>(row.ColorBrush).Color);
        Assert.True(HasColorTab(window, "Chat actions for Building the prototype · Chat color · Azure"));
        Assert.False(ColorRow(window, shared.Id)!.HasColor);
        Assert.Same(current, window.CurrentChat);
        Assert.Equal("Continue this later", current.Draft);
        Assert.Same(file, Assert.Single(current.Files));
        Assert.Equal(pending.Id, Assert.Single(current.LocalQueue).Id);
        Assert.Equal(pending.Id, Assert.Single(host.Store.QueuedInputs(chat.Id)).Id);
        Assert.Equal(2, host.Store.Messages(chat.Id).Count);
        Assert.Equal(settings, host.Settings);
        Assert.True(current.NeedsProviderReview);
        Assert.True(host.ReviewProvider(chat.Id).NeedsConfirmation);
        current.Files.Clear();
    });

    [AvaloniaFact]
    public Task ChatColorsProjectInheritanceSurvivesFilteringAndClearingInCompactAndWideLayouts() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var folder = Path.Combine(host.Profile.Root, "app");
        var project = host.Store.CreateProject("Desktop", [new(folder)]);
        var first = host.CreateChat("Packaging", folder);
        var second = host.CreateChat("Accessibility", folder);
        host.Store.Pin(first.Id, true);
        await window.OpenAsync(first.Id);
        await window.OpenAsync(second.Id);
        var answer = host.Store.Append(first.Id, new("assistant", "Ready for review"));
        async Task ProjectColorAsync(string label)
        {
            var library = window.ProjectsAsync();
            var sheet = await ModalAsync(window);
            Click(ButtonNamed(sheet, "Manage"));
            Click(ButtonNamed(sheet, "Project color"));
            var editor = await ChildEditorAsync(sheet, "Project color");
            ColorOption(editor, label).IsChecked = true;
            Click(editor.Accept);
            await UntilAsync(() => !editor.IsVisible, "The project color editor did not close.");
            Click(sheet.Cancel);
            await library;
        }
        await ProjectColorAsync("Orange");
        Assert.Equal(ChatColor.Orange, host.Store.ProjectColors()[project.Id].Choice);
        await UntilAsync(() => ColorRow(window, first.Id)?.Tint is { Swatch: ChatColor.Orange, Inherited: true },
            "The pinned chat did not inherit the project color.");
        var pinned = ColorRow(window, first.Id)!;
        Assert.Equal(answer.Sequence, pinned.UnreadSequence);
        Assert.Equal("NEW", pinned.Age);
        Assert.Contains("Project color · Orange", pinned.Tooltip);
        Assert.True(HasColorTab(window, "Chat actions for Accessibility · Project color · Orange"));
        var picker = await ChatColorPickerAsync(window, second.Id);
        Assert.True(ColorOption(picker, "Use project color · Orange").IsChecked);
        ColorOption(picker, "Violet").IsChecked = true;
        Click(picker.Accept);
        await UntilAsync(() => ColorRow(window, second.Id)?.Tint is { Swatch: ChatColor.Violet, Inherited: false },
            "No explicit chat color was applied.");
        Frame(window, "chat-color-wide");
        AssertColorMark(window, window.Pinned, first.Id);
        AssertColorMark(window, window.Recent, second.Id);
        Assert.Equal(answer.Sequence, host.Store.UnreadCompletion(first.Id));
        window.Width = 940;
        window.Height = 590;
        window.UpdateLayout();
        await window.OpenAsync(second.Id);
        await UntilAsync(() => !window.Pinned.IsVisible && window.Recent.ItemCount == 2, "Compact list did not reflow.");
        Frame(window, "chat-color-compact");
        AssertColorMark(window, window.Recent, first.Id);
        AssertColorMark(window, window.Recent, second.Id);
        window.Query.Text = "Packaging";
        await UntilAsync(() => ColorRow(window, second.Id) == null, "Search did not narrow the list.");
        Assert.True(HasColorTab(window, "Chat actions for Accessibility · Chat color · Violet"));
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        Frame(window, "chat-color-small");
        picker = await ChatColorPickerAsync(window, second.Id);
        Assert.True(ColorOption(picker, "Violet").IsChecked);
        ColorOption(picker, "Use project color · Orange").IsChecked = true;
        Frame(picker, "chat-color-small-picker");
        InWindow(picker, picker.Cancel);
        InWindow(picker, picker.Accept);
        Click(picker.Accept);
        await UntilAsync(() => HasColorTab(window, "Chat actions for Accessibility · Project color · Orange"),
            "An open tab outside the search results lost its project color.");
        await ProjectColorAsync("No project color");
        Assert.Null(host.Store.ProjectColors()[project.Id].Choice);
        Assert.True(HasColorTab(window, "Chat actions for Accessibility"));
        Assert.False(ColorRow(window, first.Id)!.HasColor);
    });

    [AvaloniaFact]
    public Task ChatColorsLeaveRunningAndArchivedChatsIntact() => WithWindowAsync(async (window, provider) =>
    {
        var host = window.Host;
        var active = host.CreateChat("Current");
        var parked = host.CreateChat("Previous chat");
        host.Store.SetColor(host.Store.ChatColors([active.Id])[active.Id], ChatColor.Green);
        host.Store.Archive(parked.Id, true);
        await window.OpenAsync(active.Id);
        window.CurrentChat.Draft = "Pause until ready";
        var running = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        try
        {
            var picker = await ChatColorPickerAsync(window, parked.Id);
            ColorOption(picker, "Rose").IsChecked = true;
            Click(picker.Accept);
            await UntilAsync(() => ColorRow(window, active.Id)?.Running == true, "No live indicator in the sidebar.");
            Frame(window, "chat-color-running");
            AssertColorMark(window, window.Recent, active.Id);
            Assert.Equal("LIVE", ColorRow(window, active.Id)!.Age);
            Assert.Equal(active.Id, window.CurrentChat.Id);
            Assert.Equal(ChatColor.Rose, host.Store.ChatColors([parked.Id])[parked.Id].Choice);
            Assert.True(host.Store.Get(parked.Id)!.Archived);
            Assert.False(running.IsCompleted);
        }
        finally { provider.Finish.TrySetResult(); }
        await running;
    });

    [AvaloniaFact]
    public Task ChatColorsRefuseAStalePickerAndRespectTheOtherWindow() => WithWindowAsync(async (window, _) =>
    {
        var id = window.Host.CreateChat("Review progress").Id;
        await window.OpenAsync(id);
        using var peer = new SessionStore(window.Host.Profile.SessionsPath);
        var picker = await ChatColorPickerAsync(window, id);
        ColorOption(picker, "Rose").IsChecked = true;
        peer.SetColor(peer.ChatColors([id])[id], ChatColor.Cyan);
        Click(picker.Accept);
        Assert.True(picker.IsVisible);
        Assert.Contains("Reopen the color picker", picker.Error.Text);
        Assert.Equal(ChatColor.Cyan, peer.ChatColors([id])[id].Choice);
        Click(picker.Cancel);
        await UntilAsync(() => ColorRow(window, id)?.Tint?.Swatch == ChatColor.Cyan, "A peer's color change was lost.");
        var fresh = await ChatColorPickerAsync(window, id);
        Assert.True(ColorOption(fresh, "Cyan").IsChecked);
        Click(fresh.Cancel);
    });
}
