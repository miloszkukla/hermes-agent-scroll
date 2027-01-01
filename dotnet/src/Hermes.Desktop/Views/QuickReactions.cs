using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView
{
    private ChatItem[] _reactionRows = [];
    private (long, long)? _reactionMarker;
    private int _reactionRequest;
    internal Flyout? ReactionPicker { get; private set; }

    private void ResetReactions()
    {
        ++_reactionRequest;
        _reactionRows = [];
        _reactionMarker = null;
        ReactionPicker?.Hide();
    }

    // Only the realized, displayed rows participate. A page being read may be
    // different from the one receiving live replies, even in the same pane.
    internal async Task ObserveReactionsAsync(SessionStore store, (long, long) marker, CancellationToken token)
    {
        if (_chat is not { Id: { } id, Remote: false, ApiManaged: false, IsGroup: false } chat || !IsLoaded) return;
        var rows = Transcript.GetRealizedContainers().Select(control => control.DataContext).OfType<ChatItem>()
            .Where(item => item.HasActions && !item.Interrupted && item.Source.Sequence > 0)
            .Take(512).ToArray();
        if (marker == _reactionMarker && rows.SequenceEqual(_reactionRows)) return;
        int request = ++_reactionRequest;
        var messages = rows.Select(row => row.Source).ToArray();
        var values = await Task.Run(() => store.ReadReactions(id, messages), token);
        if (request != _reactionRequest || _chat != chat || chat.Id != id || token.IsCancellationRequested) return;
        foreach (var row in rows)
            row.UpdateReaction(chat.Removed ? null : values.GetValueOrDefault(row.Source.Sequence));
        _reactionRows = rows;
        _reactionMarker = marker;
    }

    private void React(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatItem { Reaction: { CanChange: true } expected } item } button ||
            _chat is not { Id: { } id } chat) return;
        var owner = Owner;
        if (!owner.ReactionVisible(chat, item)) return;
        ReactionPicker?.Hide();
        var grid = new Grid { RowDefinitions = new("Auto,Auto"), ColumnDefinitions = new("*,*,*"),
            RowSpacing = 4, ColumnSpacing = 4, Width = 244 };
        KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.Cycle);
        var picker = new Flyout { Content = grid };
        ReactionPicker = picker;
        var buttons = new List<Button>();
        foreach (var (emoji, name) in ChatItem.QuickReactions)
        {
            bool selected = expected.Emoji == emoji;
            string label = selected ? "Remove " + name + " reaction" : "React with " + name;
            var action = Ui.Button("", (_, _) =>
            {
                if (ReactionPicker != picker) return;
                picker.Hide();
                if (chat.Id == id && _chat == chat && button.DataContext == item)
                    owner.Run(() => owner.ChangeReactionAsync(chat, item, expected, selected ? null : emoji));
            }, selected ? "selected" : "flat");
            action.Padding = new Thickness(3, 5);
            action.HorizontalContentAlignment = HorizontalAlignment.Center;
            action.Content = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = emoji, FontSize = 19, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = name, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center }
                }
            };
            AutomationProperties.SetName(action, label);
            ToolTip.SetTip(action, label);
            Grid.SetRow(action, buttons.Count / 3);
            Grid.SetColumn(action, buttons.Count % 3);
            grid.Children.Add(action);
            buttons.Add(action);
        }
        grid.KeyDown += (_, key) =>
        {
            int index = buttons.FindIndex(button => button.IsFocused);
            if (index < 0) return;
            int delta = key.Key switch { Key.Right => 1, Key.Left => -1, Key.Up or Key.Down => 3, _ => 0 };
            if (delta == 0) return;
            buttons[(index + delta + buttons.Count) % buttons.Count].Focus();
            key.Handled = true;
        };
        picker.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (ReactionPicker == picker && picker.IsOpen)
                (buttons.FirstOrDefault(b => b.Classes.Contains("selected")) ?? buttons[0]).Focus();
        }, DispatcherPriority.Loaded);
        picker.Closed += (_, _) => { if (ReactionPicker == picker) ReactionPicker = null; };
        picker.ShowAt(button);
    }
}

public sealed partial class MainWindow
{
    internal bool ReactionVisible(ChatViewModel chat, ChatItem item) => !_closing && _gateway == null &&
        chat == _current && !chat.Removed && !chat.Remote && !chat.ApiManaged && !chat.Archived && !chat.IsGroup &&
        item.HasActions && !item.Interrupted && chat.DisplayedItems.Contains(item);

    internal async Task ChangeReactionAsync(ChatViewModel chat, ChatItem item, MessageReaction expected, string? desired)
    {
        if (!ReactionVisible(chat, item) || item.Source.Sequence != expected.Sequence) return;
        if (item.Reaction != expected) throw new InvalidOperationException("The reaction changed. Open the picker again.");
        var host = _host;
        var saved = await Task.Run(() => host.Store.SetReaction(expected, desired), _lifetime.Token);
        if (host == _host && ReactionVisible(chat, item) && item.Reaction == expected) item.UpdateReaction(saved);
    }

    internal async Task QuickReactionsAsync(Window parent)
    {
        if (_gateway != null) throw new InvalidOperationException("Switch to a local profile to manage quick reactions.");
        var host = _host;
        var token = _lifetime.Token;
        var mode = await Task.Run(host.Store.ReadReactionMode, token);
        if (_closing || host != _host || _gateway != null) return;
        var sheet = new Sheet("Quick reactions", "Save reactions", 490, 342);
        var toggle = new CheckBox { Content = "Show quick reaction buttons in private chats", IsChecked = mode.Enabled };
        sheet.Form.Children.Add(toggle);
        sheet.Form.Children.Add(Ui.Label($"Saved for {host.Profile.Name} on this device. Choose a reaction again to remove it. " +
            "Earlier badges stay visible when the buttons are off."));
        sheet.Form.Children.Add(Ui.Label("Reactions stay out of model requests, shared chats, exports and backups. " +
            "Save reactions applies this choice immediately.", "muted"));
        sheet.Save = async () =>
        {
            if (_closing || host != _host || _gateway != null) throw new InvalidOperationException("The profile changed.");
            bool enabled = toggle.IsChecked == true;
            await Task.Run(() => host.Store.SetReactionMode(mode, enabled), token);
        };
        if (await sheet.OpenAsync(parent, toggle, token) && _host == host) await ObservePanesAsync();
    }
}
