using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void ReadingKey(MainWindow window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.Control)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void InWindow(Window owner, Control control)
    {
        Assert.True(control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0);
        var location = control.TranslatePoint(default, owner)!.Value;
        Assert.InRange(location.X, -.5, owner.Bounds.Width - control.Bounds.Width + .5);
        Assert.InRange(location.Y, -.5, owner.Bounds.Height - control.Bounds.Height + .5);
    }

    [AvaloniaFact]
    public Task ReadingSettingsScaleComposerWithoutSendingOrChangingTheRoute() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var id = host.CreateChat("Earlier decisions").Id;
        host.Store.AppendBatch(id, [new("user", "A note"), new("assistant", "Saved")]);
        var pending = host.Store.EnqueueInput(id, "Held message", []);
        host.Configure(host.Settings with { BaseUrl = "https://changed.example.invalid" });
        await window.OpenAsync(id);
        var settings = host.Settings;
        var chat = window.CurrentChat;
        Assert.True(chat.NeedsProviderReview);
        var file = new ChatAttachment("notes.md", "text/plain", "SGVsbG8=");
        chat.Files.Add(file);
        chat.Draft = "Unsent planning";
        var editor = window.Chat.Composer;
        editor.Focus();
        editor.SelectionStart = 2;
        editor.SelectionEnd = 8;
        ReadingKey(window, PhysicalKey.Equal, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.Equal(125, window.Reading.Scale);
        Assert.Equal(16 * 125d / 110, editor.FontSize, 5);
        ReadingKey(window, PhysicalKey.Equal);
        Assert.Equal(150, window.Reading.Scale);
        ReadingKey(window, PhysicalKey.Minus);
        Assert.Equal(125, window.Reading.Scale);
        ReadingKey(window, PhysicalKey.Digit0);
        Assert.Equal(110, window.Reading.Scale);
        Assert.Equal(16, editor.FontSize);
        ReadingKey(window, PhysicalKey.NumPadAdd);
        Assert.Equal(125, window.Reading.Scale);
        ReadingKey(window, PhysicalKey.Minus, RawInputModifiers.Control | RawInputModifiers.Shift);
        ReadingKey(window, PhysicalKey.Digit0, RawInputModifiers.Control | RawInputModifiers.Shift);
        ReadingKey(window, PhysicalKey.Minus, RawInputModifiers.Control | RawInputModifiers.Alt);
        Assert.Equal(125, window.Reading.Scale);
        window.KeyPress(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "ß");
        window.KeyRelease(Key.OemPlus, RawInputModifiers.Control, PhysicalKey.Equal, "ß");
        Assert.Equal(125, window.Reading.Scale);
        window.KeyPress(Key.OemCloseBrackets, RawInputModifiers.Meta, PhysicalKey.BracketRight, "+");
        window.KeyRelease(Key.OemCloseBrackets, RawInputModifiers.Meta, PhysicalKey.BracketRight, "+");
        Assert.Equal(150, window.Reading.Scale);
        ReadingKey(window, PhysicalKey.Minus);
        Assert.True(editor.IsFocused);
        Assert.Equal(2, editor.SelectionStart);
        Assert.Equal(8, editor.SelectionEnd);
        Assert.Equal("Unsent planning", chat.Draft);
        Assert.Same(file, Assert.Single(chat.Files));
        Assert.Equal(pending.Id, Assert.Single(chat.LocalQueue).Id);
        Assert.Equal(pending.Id, Assert.Single(host.Store.QueuedInputs(id)).Id);
        Assert.Equal(2, host.Store.Messages(id).Count);
        Assert.Equal(settings, host.Settings);
        Assert.True(chat.NeedsProviderReview);
        Assert.True(host.ReviewProvider(id).NeedsConfirmation);
        window.Query.IsVisible = true;
        window.Query.Focus();
        ReadingKey(window, PhysicalKey.Minus);
        Assert.True(window.Query.IsFocused);
        Assert.Equal(125, window.Reading.Scale);
        chat.Files.Clear();
    });

    [AvaloniaFact]
    public Task ReadingSettingsFitMinimumWindowAndKeepApplyAndSendAvailable() => WithWindowAsync(async (window, _) =>
    {
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        var chat = window.CurrentChat;
        chat.Draft = "How do I build the app?";
        await window.SendAsync();
        var task = window.ReadingSettingsAsync();
        var sheet = await ModalAsync(window);
        Click(ButtonNamed(sheet, "175%"));
        var density = sheet.GetVisualDescendants().OfType<ComboBox>().Single();
        density.SelectedItem = SessionDensity.Detailed;
        Frame(sheet, "reading-scale-small-dialog");
        InWindow(sheet, sheet.Cancel);
        InWindow(sheet, sheet.Accept);
        Assert.Equal(16, window.Chat.Composer.FontSize);
        Click(sheet.Accept);
        await task;
        chat.Draft = "Please explain the test output";
        Frame(window, "reading-scale-small");
        Assert.Equal(650, window.Bounds.Width);
        Assert.Equal(500, window.Bounds.Height);
        Assert.Equal(new ReadingPreferences(175, SessionDensity.Detailed), window.Reading);
        Assert.Equal(16 * 175d / 110, window.Chat.Composer.FontSize, 5);
        InWindow(window, window.Chat.Composer);
        InWindow(window, window.Chat.SendButton);
        Assert.True(window.Chat.SendButton.IsEnabled);
        Assert.True(window.Chat.Transcript.Bounds.Height > 60);
        Assert.False(window.Sidebar.IsVisible);

        task = window.ReadingSettingsAsync();
        sheet = await ModalAsync(window);
        Click(ButtonNamed(sheet, "Reset"));
        Click(sheet.Cancel);
        await task;
        Assert.Equal(new ReadingPreferences(175, SessionDensity.Detailed), ReadingPreferences.Read(window.Host.Profile));
        chat.Draft = "";
        await window.SwitchProfileAsync("other");
        Assert.Equal(new ReadingPreferences(175, SessionDensity.Detailed), window.Reading);
        Assert.Equal(16 * 175d / 110, window.Chat.Composer.FontSize, 5);
    });

    [AvaloniaFact]
    public Task ReadingSettingsMaxSizeKeepsExplicitApprovalAtMinimumWindow() => WithWindowAsync(async (window, _) =>
    {
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        var chat = window.CurrentChat;
        Assert.Equal(25 * 175d / 110, window.Chat.Composer.FontSize, 5);
        chat.Draft = "Write test note";
        var turn = window.SendAsync();
        var approval = await ModalAsync(window);
        Frame(approval, "reading-scale-approval");
        InWindow(approval, approval.Accept);
        InWindow(approval, approval.Cancel);
        Assert.Equal("Deny", approval.Cancel.Content);
        Assert.Equal("Allow once", approval.Accept.Content);
        approval.KeyPressQwerty(PhysicalKey.Digit0, RawInputModifiers.Control);
        approval.KeyReleaseQwerty(PhysicalKey.Digit0, RawInputModifiers.Control);
        Assert.Equal(175, window.Reading.Scale);
        Assert.True(approval.IsVisible);
        Click(approval.Cancel);
        await turn;
        Assert.True(Assert.Single(chat.Items, row => row.IsTool).IsError);
        Assert.False(File.Exists(Path.Combine(chat.Workspace!, "note.md")));
        chat.Draft = "Keep this longer follow-up available to review in the composer.";
        Frame(window, "reading-scale-maximum");
        InWindow(window, window.Chat.Composer);
        InWindow(window, window.Chat.SendButton);
        Assert.True(window.Chat.Transcript.Bounds.Height > 60);
    }, host =>
    {
        host.Configure(host.Settings with
        {
            ChatTextSize = 24, Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project")).FullName
        });
        new ReadingPreferences(175, SessionDensity.Detailed).Save(host.Profile, new());
    });

    [AvaloniaFact]
    public Task ReadingSettingsReflowSidebarAndMarkdownWithoutReloadingChats() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var pinned = host.CreateChat("Accessibility checklist for the release candidate");
        host.Store.Pin(pinned.Id, true);
        var regular = host.CreateChat("Build and test the desktop application");
        host.Store.AppendBatch(regular.Id, [
            new("user", "What should I run?"),
            new("assistant", FixtureProvider.Reply)
        ]);
        await window.OpenAsync(regular.Id);
        var chat = window.CurrentChat;
        var original = chat.Items.ToArray();
        window.Width = 1380;
        window.Height = 970;
        Frame(window, "reading-scale-compact");
        var rows = window.Recent.ItemsSource;
        double Height(ListBox list)
        {
            var container = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0));
            Assert.True(container.IsEffectivelyVisible);
            return container.Bounds.Height;
        }
        double compact = Height(window.Recent);
        foreach (var density in new[] { SessionDensity.Comfortable, SessionDensity.Detailed })
        {
            var editing = window.ReadingSettingsAsync();
            var sheet = await ModalAsync(window);
            Click(ButtonNamed(sheet, "150%"));
            sheet.GetVisualDescendants().OfType<ComboBox>().Single().SelectedItem = density;
            Frame(sheet, "reading-scale-dialog");
            Click(sheet.Accept);
            await editing;
            Frame(window, density == SessionDensity.Detailed ? "reading-scale-wide" : "reading-scale-comfortable");
            Assert.Equal(new ReadingPreferences(150, density), window.Reading);
            Assert.Same(chat, window.CurrentChat);
            Assert.Same(rows, window.Recent.ItemsSource);
            Assert.Equal(original, chat.Items);
            Assert.True(Height(window.Recent) > compact);
            Assert.True(Height(window.Pinned) > compact);
            compact = Height(window.Recent);
            var labels = window.Pinned.GetVisualDescendants().OfType<TextBlock>().Where(b => b.IsEffectivelyVisible).ToArray();
            Assert.Contains(labels, b => b.Text?.StartsWith("Updated ") == true);
            Assert.Equal(density == SessionDensity.Detailed, labels.Any(b => b.Text?.StartsWith("Pinned ·") == true));
        }
        var text = window.Chat.Transcript.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Where(item => item.IsEffectivelyVisible).ToArray();
        var code = Assert.Single(text, item => item.Text?.Contains("dotnet build") == true);
        Assert.Equal(13 * 150d / 110, code.FontSize, 5);
        Assert.True(code.LineHeight >= code.FontSize * 1.4);
        Assert.Contains(text, item => item.FontSize > 25 && item.LineHeight > item.FontSize);
        Assert.Contains(text, item => item.Text == "What should I run?" && item.FontSize > 20);
        Assert.Null(window.CurrentChat.Warning);
    });

    [AvaloniaFact]
    public Task ReadingSettingsRemainLocalWhenOpenedFromProfileSettings() => WithWindowAsync(async (window, _) =>
    {
        var settings = window.Host.Settings;
        var editing = window.SettingsAsync();
        var parent = await ModalAsync(window);
        parent.UpdateLayout();
        parent.Form.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        Click(ButtonNamed(parent, "Reading settings"));
        var sheet = await ChildEditorAsync(parent, "Reading settings");
        Click(ButtonNamed(sheet, "90%"));
        Click(sheet.Accept);
        await UntilAsync(() => !sheet.IsVisible, "Reading settings did not close.");
        Click(parent.Cancel);
        Assert.False(await editing);
        Assert.Equal(settings, window.Host.Settings);
        Assert.Equal(90, window.Reading.Scale);
        Assert.Equal(16 * 90d / 110, window.Chat.Composer.FontSize, 5);
        Assert.Equal(90, ReadingPreferences.Read(window.Host.Profile).Scale);
    });

    [AvaloniaFact]
    public Task ReadingSettingsKeepTheVisibleMessageOnAnEarlierPage() => WithWindowAsync(async (window, _) =>
    {
        var session = window.Host.CreateChat("History");
        window.Host.Store.AppendBatch(session.Id, SavedConversation(204));
        await window.OpenAsync(session.Id);
        var chat = window.CurrentChat;
        var list = window.Chat.Transcript;
        Frame(window, "reading-scale-current");
        var target = chat.Items[8];
        window.Chat.FindItem(target);
        Frame(window, "reading-scale-earlier");
        var container = Assert.IsType<ListBoxItem>(list.ContainerFromItem(target));
        double before = container.TranslatePoint(default, list)!.Value.Y;
        Assert.False(chat.Following);
        ReadingKey(window, PhysicalKey.Equal);
        var moved = Assert.IsType<ListBoxItem>(list.ContainerFromItem(target));
        Assert.InRange(Math.Abs(moved.TranslatePoint(default, list)!.Value.Y - before), 0, 4);
        Assert.False(chat.Following);
    });

    [AvaloniaFact]
    public Task ReadingSettingsReflowBothPanesWithoutChangingStreamingOrDrafts() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause to check the release notes";
        var send = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await UntilAsync(() => chat.Items.LastOrDefault()?.Text == "In progress", "The left conversation did not start.");
        chat.Draft = "Left draft";
        await window.SplitAsync();
        window.Width = 905;
        window.Height = 600;
        var right = window.CurrentChat;
        right.Draft = "What should I run?";
        await window.SendAsync();
        right.Draft = "Right draft";
        window.Chat.Composer.Focus();
        for (int i = 0; i < 4; i++) ReadingKey(window, PhysicalKey.Equal);
        Frame(window, "reading-scale-split");
        Assert.True(window.SplitOpen);
        Assert.Same(right, window.CurrentChat);
        Assert.Same(chat, window.OtherPane?.DataContext);
        Assert.True(window.Chat.Composer.IsFocused);
        Assert.Equal(175, window.Reading.Scale);
        Assert.Equal(window.Chat.Composer.FontSize, window.OtherPane!.Composer.FontSize);
        InWindow(window, window.OtherPane.StopButton);
        InWindow(window, window.Chat.SendButton);
        var indicator = Assert.Single(window.OtherPane.Feedback.GetVisualDescendants().OfType<ProgressBar>());
        Assert.Equal(54, indicator.Bounds.Width);
        Assert.True(chat.Busy);
        var streamed = Assert.Single(window.OtherPane.Transcript.GetVisualDescendants().OfType<SelectableTextBlock>(),
            b => b.Text == "In progress" && b.IsEffectivelyVisible);
        Assert.Equal(15 * 175d / 110, streamed.FontSize, 5);
        Assert.True(streamed.LineHeight >= streamed.FontSize * 1.4);
        provider.Finish.TrySetResult();
        await send;
        Assert.Equal("Finished", chat.Items.Last().Text);
        Assert.Equal("Left draft", chat.Draft);
        Assert.Equal("Right draft", right.Draft);
    });
}
