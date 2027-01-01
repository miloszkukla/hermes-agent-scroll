using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using static Hermes.Desktop.Views.MainWindow;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task TrayPreferenceRequiresSaveAndDoesNotBypassADialog() => WithWindowAsync(async (window, _) =>
    {
        Assert.Null(window.StatusIcon);
        async Task EditAsync(bool enabled, bool save)
        {
            var change = window.SettingsAsync();
            var dialog = await ModalAsync(window);
            var tabs = dialog.GetVisualDescendants().OfType<TabControl>().First();
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => t.Header is "Behavior");
            dialog.UpdateLayout();
            var setting = dialog.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content is "Show Hermes in the system tray");
            setting.IsChecked = enabled;
            Click(save ? dialog.Accept : dialog.Cancel);
            Assert.Equal(save, await change);
        }

        await EditAsync(true, false);
        Assert.Null(window.StatusIcon);
        await EditAsync(true, true);
        var icon = Assert.IsType<TrayIcon>(window.StatusIcon);
        Assert.True(window.Host.Settings.ShowTrayIcon);
        Assert.True(icon.IsVisible);
        Assert.Contains(icon, TrayIcon.GetIcons(Avalonia.Application.Current!)!);
        Assert.Equal(["Show Hermes", "Minimize", "New chat", "Routine inbox", "Quit Hermes"],
            icon.Menu!.Items.OfType<NativeMenuItem>().Where(i => i is not NativeMenuItemSeparator).Select(i => i.Header));
        window.InvokeTray(TrayAction.Minimize);
        Assert.Equal(WindowState.Minimized, window.WindowState);
        Assert.True(window.IsVisible);
        window.InvokeTray(TrayAction.Inbox);
        var inbox = await ModalAsync(window);
        Assert.Equal(WindowState.Normal, window.WindowState);
        Assert.Equal("Routine inbox · Hermes", inbox.Title);
        window.InvokeTray(TrayAction.Quit);
        Assert.True(window.IsVisible);
        Assert.True(inbox.IsVisible);
        Click(inbox.Cancel);
        await UntilAsync(() => window.OwnedWindows.Count == 0, "The inbox did not close.");
        await EditAsync(false, true);
        Assert.Null(window.StatusIcon);
        Assert.DoesNotContain(icon, TrayIcon.GetIcons(Avalonia.Application.Current!)!);
        Assert.False(window.Host.Settings.ShowTrayIcon);
    });

    [AvaloniaFact]
    public async Task TrayReportsAnInactiveTurnWithoutExposingTheTitleAndQuitsNormally()
    {
        MainWindow? closed = null;
        await WithWindowAsync(async (window, provider) =>
        {
            closed = window;
            var icon = Assert.IsType<TrayIcon>(window.StatusIcon);
            window.CurrentChat.Draft = "Pause Private project code";
            var chat = window.CurrentChat;
            var sending = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            window.InvokeTray(TrayAction.NewChat);
            await UntilAsync(() => window.CurrentChat != chat, "The tray did not open a new chat.");
            provider.Finish.TrySetResult();
            await sending;
            Assert.Equal("Hermes Agent · 1 updated", icon.ToolTipText);
            Assert.DoesNotContain("Private", icon.ToolTipText);
            window.UpdateLayout();
            var tab = Assert.Single(window.Tabs.GetVisualDescendants().OfType<Button>(), b =>
                AutomationProperties.GetName(b)?.Contains("New activity") == true);
            Frame(window, "tab-activity");
            Click(tab);
            await UntilAsync(() => window.CurrentChat.Id == chat.Id, "The updated tab did not reopen.");
            Assert.Equal("Hermes Agent", icon.ToolTipText);
        }, host => host.Configure(host.Settings with { ShowTrayIcon = true }));
        Assert.Null(closed!.StatusIcon);
    }
}
