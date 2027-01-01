using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Keep only identifiers for inactive tabs. Large transcripts remain in the session store.
    private readonly record struct TabId(string? Session, string? Room)
    {
        public static TabId Of(ChatViewModel chat) => new(chat.Id, chat.RoomId);
    }

    private readonly List<TabId> _tabs = [];
    private readonly Dictionary<TabId, string> _tabNames = [];
    private readonly HashSet<TabId> _updatedTabs = [];

    private void MarkUpdated(ChatViewModel chat)
    {
        var key = TabId.Of(chat);
        if (chat != _current && !_closing && _tabs.Contains(key) && _updatedTabs.Add(key))
            RenderTabs();
    }

    private void AdoptDraftTab(ChatViewModel chat)
    {
        int position = _tabs.IndexOf(default);
        if (position < 0) return;
        _tabs[position] = TabId.Of(chat);
        _tabNames.Remove(default);
        RecordTab(chat);
    }

    private void RecordTab(ChatViewModel chat)
    {
        var key = TabId.Of(chat);
        if (key.Session != null && !chat.Remote) _closedChats.RemoveAll(item => item.Id == key.Session);
        if (!_tabs.Contains(key)) _tabs.Add(key);
        _tabNames[key] = chat.Title;
        RenderTabs();
    }

    private void ForgetTab(string? id, string? room = null)
    {
        var key = new TabId(id, room);
        var closed = id == null ? _fresh : _open.GetValueOrDefault(id);
        if (closed != null && TabId.Of(closed) == key)
        {
            closed.Browser = null;
            closed.ReplyTarget = null;
        }
        if (OtherPane?.DataContext is ChatViewModel other)
        {
            if (key == TabId.Of(_current))
            {
                ActivatePane(OtherPane);
                CollapseSplit();
                Chat.Composer.Focus();
            }
            else if (key == TabId.Of(other)) CollapseSplit();
        }
        _tabs.Remove(key);
        _tabNames.Remove(key);
        _updatedTabs.Remove(key);
        RenderTabs();
    }

    private void RenderTabs()
    {
        Tabs.Children.Clear();
        var selected = TabId.Of(_current);
        _updatedTabs.Remove(selected);
        UpdateTray();
        var waiting = _pendingRequests.Where(item => item.Parked && RequestCurrent(item.Owner)).ToArray();
        RequestCenter.IsVisible = waiting.Length > 0;
        RequestCenter.Content = waiting.Length == 0 ? null : ReviewBadge(waiting[0], waiting.Length);
        foreach (var key in _tabs)
        {
            bool active = key == selected;
            var pending = waiting.FirstOrDefault(item => item.Owner.Id == key.Session);
            var title = _tabNames.GetValueOrDefault(key, "New chat");
            var tab = new Border { CornerRadius = new(7), HorizontalAlignment = HorizontalAlignment.Center };
            if (active || pending != null) tab.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Stage"));
            var select = Ui.Button("", (s, e) =>
            {
                if (active) ChatMenu(s, e);
                else Run(() => VisitTabAsync(key));
            }, "flat");
            select.Padding = new Thickness(12, 7);
            var label = new TextBlock { Text = title, MaxWidth = active ? 250 : 146, TextTrimming = TextTrimming.CharacterEllipsis };
            var content = Ui.Row(label);
            content.VerticalAlignment = VerticalAlignment.Center;
            var tint = _gateway == null && key.Session is { } id ? _chatTints.GetValueOrDefault(id) : null;
            if (tint != null)
            {
                label.MaxWidth -= 13;
                content.Children.Insert(0, ColorMark(tint));
            }
            bool updated = _updatedTabs.Contains(key);
            if (updated)
            {
                var dot = new Border { Width = 8, Height = 8, CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Center };
                dot.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Primary"));
                content.Children.Insert(0, dot);
            }
            if (active) content.Children.Add(new SymbolIcon { Symbol = Symbol.ChevronDown, FontSize = 13 });
            select.Content = content;
            var description = updated ? title + " · New activity" : title;
            if (tint != null) description += " · " + tint.Description;
            AutomationProperties.SetName(select, (active ? "Chat actions for " : "Switch to ") + description);
            ToolTip.SetTip(select, description);
            Control face = pending == null ? select : Ui.Row(select, ReviewBadge(pending));
            if (_tabs.Count > 1)
            {
                var close = Ui.Button("", (_, _) => Run(() => CloseTabAsync(key)), "compact");
                close.Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 13 };
                close.Padding = new Thickness(4);
                ToolTip.SetTip(close, "Close tab");
                AutomationProperties.SetName(close, "Close " + title);
                var strip = Ui.Row(face, close);
                strip.Spacing = 0;
                tab.Child = strip;
            }
            else tab.Child = face;
            tab.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(tab).Properties.IsMiddleButtonPressed)
                {
                    e.Handled = true;
                    Run(() => CloseTabAsync(key));
                }
            };
            Tabs.Children.Add(tab);
            if (active)
                Dispatcher.UIThread.Post(() =>
                {
                    if (tab.Parent == Tabs) tab.BringIntoView();
                }, DispatcherPriority.Loaded);
        }
    }

    internal Task NextTabAsync(int direction)
    {
        if (_tabs.Count < 2) return Task.CompletedTask;
        var index = _tabs.IndexOf(TabId.Of(_current));
        return VisitTabAsync(_tabs[(index + direction + _tabs.Count) % _tabs.Count]);
    }

    private Task VisitTabAsync(TabId key) => key switch
    {
        { Room: { } room } => OpenGroupAsync(room),
        { Session: { } session } => OpenAsync(session),
        _ => FreshAsync()
    };

    internal Task CloseCurrentTabAsync() => CloseTabAsync(TabId.Of(_current));

    private async Task CloseTabAsync(TabId key)
    {
        var index = _tabs.IndexOf(key);
        if (index < 0) return;
        bool active = key == TabId.Of(_current);
        var host = _host;
        var gateway = _gateway;
        if (key.Session != null && _ownedCodex is { } codex && codex.SessionId == key.Session &&
            !await StopCodexAsync(codex)) return;
        if (active) await SaveDraftAsync(_current);
        if (_closing || host != _host || gateway != _gateway || _tabs.IndexOf(key) != index) return;
        RememberClosed(key, index);
        bool split = SplitOpen;
        ForgetTab(key.Session, key.Room);
        if (!active || split) return;
        if (_tabs.Count == 0) await FreshAsync();
        else await VisitTabAsync(_tabs[Math.Min(index, _tabs.Count - 1)]);
    }
}
