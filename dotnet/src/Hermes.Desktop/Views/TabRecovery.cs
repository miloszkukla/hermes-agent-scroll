using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Hermes.Application;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record ClosedChat(AgentHost Host, string Id, DateTimeOffset Created, int Position);

    private readonly List<ClosedChat> _closedChats = [];
    private readonly List<ArchiveUndo> _archiveUndo = [];
    private ArchiveUndo? _shownArchive;
    private bool _recoveringTab;

    private void SetRecoveringTab(bool active)
    {
        _recoveringTab = active;
        ArchiveNotice.IsEnabled = !active;
    }

    private bool LocalRecovery => _ready && !_closing && !_checkingClose && !_settingsOpen &&
        _gateway == null && _live == null && !_current.Remote && !_current.IsGroup &&
        _questions.CurrentCount != 0 && !OwnedWindows.Any(window => window.IsVisible);

    private bool RecoveryShortcut(KeyEventArgs e)
    {
        static bool Editing(object? control) => control is Visual visual &&
            visual.GetSelfAndVisualAncestors().Any(node => node is TextBox or NumericUpDown or
                ComboBox or AutoCompleteBox or DatePicker or TimePicker or Slider);

        var modifiers = e.KeyModifiers;
        bool reopen = e.Key == Key.T && modifiers.HasFlag(KeyModifiers.Shift);
        if (reopen) modifiers &= ~KeyModifiers.Shift;
        if (modifiers is not (KeyModifiers.Meta or KeyModifiers.Control) || !LocalRecovery ||
            _recoveringTab || e.Handled || Editing(e.Source) || Editing(FocusManager?.GetFocusedElement())) return false;
        if (reopen && _closedChats.Count != 0) Run(ReopenClosedTabAsync);
        else if (e.Key == Key.Z && _archiveUndo.Count != 0) Run(UndoLastArchiveAsync);
        else return false;
        return true;
    }

    private void ResetTabRecovery()
    {
        _closedChats.Clear();
        _archiveUndo.Clear();
        HideArchiveNotice();
    }

    private void AddRecoveryActions(List<(string, Action)> actions)
    {
        if (!LocalRecovery) return;
        if (_closedChats.Count != 0) actions.Add(("Reopen closed tab", () => Run(ReopenClosedTabAsync)));
        if (_archiveUndo.Count != 0) actions.Add(("Undo a recent archive…", () => Run(PickArchiveAsync)));
    }

    private void RememberClosed(TabId key, int index)
    {
        if (!LocalRecovery || key.Room != null || key.Session is not { } id || _ownedModel?.SessionId == id || _ownedCodex?.SessionId == id ||
            _open.GetValueOrDefault(id) is { Busy: true } or { Submitting: true } or { Removed: true } ||
            _host.Store.Get(id) is not { Archived: false, ApiManaged: false } row) return;
        _closedChats.RemoveAll(entry => entry.Id == id);
        _closedChats.Add(new(_host, id, row.CreatedAt, index));
        if (_closedChats.Count > 50) _closedChats.RemoveAt(0);
    }

    internal async Task ReopenClosedTabAsync()
    {
        if (!LocalRecovery || _recoveringTab) return;
        SetRecoveringTab(true);
        try
        {
            while (_closedChats.Count != 0)
            {
                var entry = _closedChats[^1];
                var key = new TabId(entry.Id, null);
                if (entry.Host != _host || _tabs.Contains(key) || _ownedModel?.SessionId == entry.Id || _ownedCodex?.SessionId == entry.Id ||
                    _host.Store.Get(entry.Id) is not { Archived: false, ApiManaged: false } row ||
                    row.CreatedAt != entry.Created)
                {
                    _closedChats.RemoveAt(_closedChats.Count - 1);
                    continue;
                }
                if (_open.GetValueOrDefault(entry.Id) is { Busy: true } or { Submitting: true })
                    throw new InvalidOperationException("The closed chat is busy. Try again when it finishes.");

                // Use a fresh selection so edits made since the tab closed are visible.
                // OpenAsync validates it again after saving the current editor and reading history.
                var choice = _host.Sessions.Capture(entry.Id);
                if (choice.CreatedAt != entry.Created) throw new InvalidOperationException("That chat changed.");
                await OpenAsync(entry.Id, choice);
                if (entry.Host != _host || _gateway != null || _current.Id != entry.Id || !_tabs.Remove(key)) return;
                _tabs.Insert(Math.Min(entry.Position, _tabs.Count), key);
                RenderTabs();
                return;
            }
            _current.ShowNotice("No closed private chat is available in this window.");
        }
        finally { SetRecoveringTab(false); }
    }

    private void ForgetArchivedChat(string id)
    {
        _closedChats.RemoveAll(item => item.Id == id);
        _archiveUndo.RemoveAll(item => item.Id == id);
        if (_shownArchive?.Id == id) HideArchiveNotice();
    }

    internal async Task ArchiveForUndoAsync(SessionChoice choice)
    {
        if (!LocalRecovery || _recoveringTab) return;
        var host = _host;
        var id = choice.Id;
        SetRecoveringTab(true);
        try
        {
            host.Sessions.Open(choice);
            if (_open.TryGetValue(id, out var chat)) await SaveDraftAsync(chat);
            if (!LocalRecovery || host != _host) return;
            if (_ownedModel?.SessionId == id || _ownedCodex?.SessionId == id || _open.GetValueOrDefault(id) is { Busy: true } or { Submitting: true })
                throw new InvalidOperationException("Finish the current turn before archiving this chat.");
            var archive = host.ArchiveInteractiveChat(choice);
            ForgetArchivedChat(id);
            _archiveUndo.Add(archive);
            if (_archiveUndo.Count > 10) _archiveUndo.RemoveAt(0);
            ShowArchiveNotice(archive);
            ForgetTab(id);
            if (_current.Id == id) await FreshAsync();
            else await RefreshAsync();
        }
        finally { SetRecoveringTab(false); }
    }

    private void ShowArchiveNotice(ArchiveUndo archive)
    {
        _shownArchive = archive;
        var label = new TextBlock
        {
            Text = "Archived · " + archive.Title, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, MaxLines = 1
        };
        // Each button captures its own receipt. A stale event cannot undo a later archive.
        var undo = Ui.Button("Undo", (_, _) => Run(() => UndoArchiveAsync(archive)), "outline");
        undo.Padding = new Thickness(12, 4);
        AutomationProperties.SetName(undo, "Undo archive of " + archive.Title);
        var dismiss = Ui.Button("Dismiss", (_, _) =>
        {
            if (_shownArchive == archive) HideArchiveNotice();
        }, "compact");
        var actions = Ui.Row(undo, dismiss);
        if (_archiveUndo.Count > 1)
            actions.Children.Insert(1, Ui.Button("Recent…", (_, _) => Run(PickArchiveAsync), "compact"));
        ArchiveNotice.Child = Ui.Columns(label, actions, "*,Auto");
        ArchiveNotice.IsVisible = true;
    }

    private void HideArchiveNotice()
    {
        _shownArchive = null;
        ArchiveNotice.IsVisible = false;
        ArchiveNotice.Child = null;
    }

    private async Task PickArchiveAsync()
    {
        if (!LocalRecovery || _recoveringTab) return;
        var entries = _archiveUndo.AsEnumerable().Reverse().ToArray();
        if (entries.Length == 0)
        {
            _current.ShowNotice("No recent archive is available in this window.");
            return;
        }
        string[] labels = entries.Select((entry, index) => $"{index + 1}. {entry.Title}").ToArray();
        var choice = await PickAsync(this, "Undo a recent archive", labels);
        if (choice != null && Array.IndexOf(labels, choice) is >= 0 and var selected)
            await UndoArchiveAsync(entries[selected]);
    }

    internal Task UndoLastArchiveAsync() => _archiveUndo.Count == 0 ? Task.CompletedTask :
        UndoArchiveAsync(_archiveUndo[^1]);

    private async Task UndoArchiveAsync(ArchiveUndo archive)
    {
        if (!LocalRecovery || _recoveringTab || !_archiveUndo.Contains(archive)) return;
        SetRecoveringTab(true);
        try
        {
            // A transient failure leaves the same action available for retry.
            bool restored = _host.TryUndoArchive(archive);
            ForgetArchivedChat(archive.Id);
            if (restored) _current.ShowNotice("Restored · " + archive.Title);
            else _current.Warning = "This archive changed or is no longer available. Review Archived chats.";
            await RefreshAsync();
        }
        finally { SetRecoveringTab(false); }
    }
}
