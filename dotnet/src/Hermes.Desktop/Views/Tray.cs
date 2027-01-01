using Avalonia.Controls;
using Avalonia.Threading;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal enum TrayAction { Show, Minimize, NewChat, Inbox, Quit }

    internal TrayIcon? StatusIcon { get; private set; }
    private NativeMenuItem? _trayInbox;
    private int _unreadReports;

    // Keep the taskbar/Dock entry so a lost or unsupported tray host cannot strand the window.
    private void ApplyTrayPreference()
    {
        if (!_host.Settings.ShowTrayIcon)
        {
            RemoveTray();
            return;
        }
        if (StatusIcon != null) return;
        try
        {
            var menu = new NativeMenu();
            NativeMenuItem Add(string header, TrayAction action)
            {
                var item = new NativeMenuItem(header);
                item.Click += (_, _) => Dispatcher.UIThread.Post(() => InvokeTray(action));
                menu.Items.Add(item);
                return item;
            }
            Add("Show Hermes", TrayAction.Show);
            Add("Minimize", TrayAction.Minimize);
            menu.Items.Add(new NativeMenuItemSeparator());
            Add("New chat", TrayAction.NewChat);
            _trayInbox = Add("Routine inbox", TrayAction.Inbox);
            menu.Items.Add(new NativeMenuItemSeparator());
            Add("Quit Hermes", TrayAction.Quit);
            StatusIcon = new TrayIcon();
            StatusIcon.Icon = Icon;
            StatusIcon.Menu = menu;
            StatusIcon.Clicked += (_, _) => Dispatcher.UIThread.Post(() => InvokeTray(TrayAction.Show));
            UpdateTray();
            StatusIcon.IsVisible = true;
            var app = Avalonia.Application.Current!;
            if (TrayIcon.GetIcons(app) is { } icons) icons.Add(StatusIcon);
            else TrayIcon.SetIcons(app, new TrayIcons { StatusIcon });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RemoveTray();
            _current.Warning = "Could not open the system tray. " + Ui.Error(ex);
        }
    }

    private void UpdateTray()
    {
        if (StatusIcon == null || _trayInbox == null) return;
        _trayInbox.IsEnabled = _gateway == null;
        string status = "Hermes Agent";
        if (_updatedTabs.Count != 0) status += $" · {_updatedTabs.Count} updated";
        if (_gateway == null && _unreadReports != 0) status += $" · {_unreadReports} unread reports";
        if (StatusIcon.ToolTipText != status) StatusIcon.ToolTipText = status;
    }

    internal void InvokeTray(TrayAction action)
    {
        if (_closing || StatusIcon == null) return;
        Window active = this;
        while (active.OwnedWindows.LastOrDefault(w => w.IsVisible) is Window child) active = child;
        if (action == TrayAction.Minimize && active == this && !_checkingClose)
        {
            WindowState = WindowState.Minimized;
            return;
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        active.Activate();
        if (active != this || _checkingClose) return;
        switch (action)
        {
            case TrayAction.NewChat: Run(FreshAsync); break;
            case TrayAction.Inbox when _gateway == null: Run(InboxAsync); break;
            case TrayAction.Quit: Close(); break;
        }
    }

    private void RemoveTray()
    {
        if (StatusIcon == null) return;
        if (Avalonia.Application.Current is { } app) TrayIcon.GetIcons(app)?.Remove(StatusIcon);
        StatusIcon.Dispose();
        StatusIcon = null;
        _trayInbox = null;
    }
}
