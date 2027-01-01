using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed class Room(string id)
    {
        public ChatViewModel Chat { get; } = new() { RoomId = id, Remote = true };
        public long Since { get; set; }
        public string? PendingId { get; set; }
        public string? PendingText { get; set; }
        public bool Refreshing { get; set; }
        public bool Posting { get; set; }
        public bool CanDisband { get; set; }
        public bool CanResume { get; set; }
        public bool CanSend { get; set; }
        public GatewayGroupState? Held { get; set; }
        public string? LastWarning { get; set; }
    }

    private readonly Dictionary<string, Room> _rooms = [];
    private readonly DispatcherTimer _groupTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    private void Groups(object? sender, RoutedEventArgs e) => Run(GroupsAsync);

    private async Task GroupsAsync()
    {
        if (_gateway == null) await GatewayAsync();
        if (_gateway is not { IsConnected: true } owner) return;
        var caps = await owner.GroupCapabilitiesAsync(_lifetime.Token);
        if (!caps.Methods.Contains("groups.list"))
            throw new InvalidOperationException("This gateway does not offer group chats.");
        var rooms = await owner.ListGroupsAsync(_lifetime.Token);
        if (_gateway != owner) return;
        var sheet = new Sheet("Group chats", null, 620, 560);
        sheet.Form.Children.Add(Ui.Label(caps.Driver
            ? "The gateway runs these rooms. Messages are shared with each participating agent’s model provider."
            : "The group driver is unavailable. You can still read existing rooms.", "muted"));
        string? selected = null;
        bool create = false;
        foreach (var item in rooms.OrderByDescending(g => g.UpdatedAt))
        {
            var members = string.Join("  ·  ", item.Members.Select(m => "@" + m.Handle));
            var button = Ui.Button("", (_, _) => { selected = item.Id; sheet.Close(true); }, "row");
            button.Content = new StackPanel
            {
                Spacing = 5, Children = { Ui.Label(item.Name, "section"), Ui.Label(members, "muted") }
            };
            sheet.Form.Children.Add(button);
        }
        if (rooms.Count == 0) sheet.Form.Children.Add(Ui.Label("No group chats yet."));
        if (caps.Driver && caps.Methods.Contains("groups.create") && caps.Profiles.Count >= 2)
            sheet.Actions.Children.Insert(0, Ui.Button("Create group", (_, _) =>
            {
                create = true;
                sheet.Close(true);
            }, "primary"));
        else if (caps.Driver && caps.Profiles.Count < 2)
            sheet.Form.Children.Add(Ui.Label("To start a group, the gateway needs at least two available profiles.", "muted"));
        await sheet.OpenAsync(this, token: _lifetime.Token);
        if (owner != _gateway) return;
        if (create) selected = await CreateGroupAsync(owner, caps);
        if (selected != null && owner == _gateway) await OpenGroupAsync(selected);
    }

    private async Task<string?> CreateGroupAsync(GatewayClient owner, GatewayGroupCapabilities caps)
    {
        var sheet = new Sheet("Create group chat", "Create group", 560, 560);
        var name = Ui.Input(null, "Group name");
        name.MaxLength = 200;
        sheet.Form.Children.Add(Ui.Field("Name", name));
        sheet.Form.Children.Add(Ui.Label("Choose 2–6 agents. Their providers will receive the conversation and may charge for each reply.", "muted"));
        var choices = caps.Profiles.Select(p => new CheckBox { Content = p }).ToArray();
        foreach (var choice in choices) sheet.Form.Children.Add(choice);

        string? id = null;
        string? intent = null;
        string? created = null;
        sheet.Save = async () =>
        {
            var roster = caps.Profiles.Where((_, i) => choices[i].IsChecked == true).ToArray();
            var title = name.Text?.Trim() ?? "";
            if (title.Length == 0 || roster.Length is < 2 or > 6)
                throw new ArgumentException("Enter a name and choose between two and six agents.");
            var next = System.Text.Json.JsonSerializer.Serialize(new { title, roster });
            if (intent != next)
            {
                id = Guid.NewGuid().ToString("N");
                intent = next;
            }
            var room = await owner.CreateGroupAsync(title, roster, id, _lifetime.Token);
            created = room.Id;
        };
        return await sheet.OpenAsync(this, name, _lifetime.Token) ? created : null;
    }

    internal async Task OpenGroupAsync(string id)
    {
        var request = ++_openRequest;
        var owner = _gateway ?? throw new InvalidOperationException("Connect to a gateway to use group chats.");
        var caps = await owner.GroupCapabilitiesAsync(_lifetime.Token);
        if (request != _openRequest || owner != _gateway) return;
        if (!_rooms.TryGetValue(id, out var room)) _rooms[id] = room = new Room(id);
        var chat = room.Chat;
        room.CanSend = caps.Driver && caps.Methods.Contains("groups.send");
        room.CanResume = caps.Driver && caps.Methods.Contains("groups.resume");
        chat.CanStop = caps.Driver && caps.Methods.Contains("groups.stop");
        room.CanDisband = caps.Methods.Contains("groups.disband");
        await RefreshGroupAsync(room, owner);
        if (request != _openRequest || owner != _gateway) return;
        Select(chat);
        await RefreshAsync();
    }

    private void RefreshActiveGroup()
    {
        if (_current.RoomId is { } id && _rooms.TryGetValue(id, out var room) &&
            !room.Refreshing && !room.Posting && _gateway is { IsConnected: true } owner)
            Run(() => RefreshGroupAsync(room, owner));
    }

    private async Task RefreshGroupAsync(Room room, GatewayClient owner)
    {
        if (room.Refreshing) return;
        room.Refreshing = true;
        var chat = room.Chat;
        try
        {
            var state = await owner.GetGroupAsync(chat.RoomId!, room.Since, _lifetime.Token);
            if (owner != _gateway || _closing) return;
            chat.Title = state.Group.Name;
            chat.Members = string.Join("   ·   ", state.Group.Members.Select(m => "@" + m.Handle));
            foreach (var entry in state.Events)
            {
                if (entry.Kind is not ("message.user" or "message.member")) continue;
                if (entry.Id == room.PendingId)
                {
                    if (chat.Draft.Trim() == room.PendingText) chat.Draft = "";
                    room.PendingId = room.PendingText = null;
                }
                var member = entry.Kind == "message.member";
                chat.Commit(new(member ? "assistant" : "user", entry.Text, Sequence: entry.Sequence,
                    Timestamp: entry.Timestamp), member ? entry.Actor : null);
            }
            room.Since = state.LastSequence;
            room.Held = state.HoldId == null ? null : state;
            chat.CanPost = room.CanSend && room.Held == null;
            chat.QueueLabel = room.Held == null ? null : $"Held · {state.Queued}";
            chat.Busy = state.Working || room.Posting;
            chat.Activity = chat.Busy ? "Group discussion in progress…" : "";
            if (chat.Warning == room.LastWarning || chat.Warning == null)
                chat.Warning = room.LastWarning = state.Error ?? (room.Held != null ? "Review the held group messages before continuing."
                    : state.Blocked ? "This group has a pending action on the gateway."
                    : !chat.CanPost ? "Group chat is read-only on this connection." : null);
            if (chat == _current)
            {
                if (Title != chat.Title + " · Hermes") RefreshHeader();
                if (state.Events.Count > 0) Chat.Follow();
            }
        }
        finally { room.Refreshing = false; }
    }

    private async Task SendGroupAsync(Room room, string text)
    {
        var chat = room.Chat;
        var owner = _gateway ?? throw new InvalidOperationException("Reconnect to the gateway.");
        if (room.PendingId == null || room.PendingText != text)
        {
            room.PendingId = Guid.NewGuid().ToString("N");
            room.PendingText = text;
        }
        room.Posting = chat.Busy = true;
        chat.Activity = "Sending to group…";
        try
        {
            await owner.SendGroupAsync(chat.RoomId!, text, room.PendingId, _lifetime.Token);
            if (chat.Draft.Trim() == text) chat.Draft = "";
            room.PendingId = room.PendingText = null;
        }
        finally { room.Posting = chat.Busy = false; }
        await RefreshGroupAsync(room, owner);
    }

    private void GroupMenu(Control target, Room room)
    {
        var chat = room.Chat;
        var options = new List<(string, Action)>
        {
            ("Group chats", () => Run(GroupsAsync)),
            ("Group members", () => Run(() => ShowTextAsync(chat.Title, chat.Members))),
            ("Refresh", RefreshActiveGroup)
        };
        if (room.Held != null)
            options.Add(("Review held messages…", () => Run(() => ReviewGroupQueueAsync(chat))));
        if (room.CanDisband)
            options.Add(("Disband group…", () => Run(async () =>
            {
                var owner = _gateway;
                if (owner == null || !await ConfirmAsync("Disband group",
                        $"Disband “{chat.Title}” on the gateway for all members? This cannot be undone.", "Disband")) return;
                await owner.DisbandGroupAsync(chat.RoomId!, _lifetime.Token);
                if (owner != _gateway) return;
                _rooms.Remove(chat.RoomId!);
                ForgetTab(null, chat.RoomId);
                await FreshAsync();
            })));
        Ui.Menu(target, options);
    }
}
