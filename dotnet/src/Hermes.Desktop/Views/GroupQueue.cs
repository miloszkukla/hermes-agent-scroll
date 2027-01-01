using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task ReviewGroupQueueAsync(ChatViewModel chat)
    {
        if (_gateway is not { } owner || _current != chat || chat.RoomId is not { } id ||
            !_rooms.TryGetValue(id, out var room) || room.Held is not { HoldId: { } hold } reviewed || room.Posting) return;
        var rows = chat.Items.Where(item => item.IsUser && reviewed.QueuedInputSequences.Contains(item.Source.Sequence)).ToList();
        bool complete = rows.Count == reviewed.Queued &&
            rows.Select(item => item.Source.Sequence).SequenceEqual(reviewed.QueuedInputSequences);
        bool canResume = room.CanResume && reviewed.CanResume && complete;
        var sheet = new Sheet("Held group messages", canResume ? "Resume queue" : null, 620, 510);
        sheet.Cancel.Content = "Keep on hold";
        sheet.Form.Children.Add(Ui.Label(chat.Title + "  ·  " + chat.Members, "section"));
        sheet.Form.Children.Add(Ui.Label(!complete ? "The queue could not be matched to the full group history. Refresh before continuing." :
            canResume ? "Resuming sends these messages to the group in order. This can incur charges on each member’s provider." :
            "The gateway is holding new work. When the operator lifts the pause, review these messages again to release them.", "muted"));
        if (complete)
            foreach (var row in rows)
            {
                sheet.Form.Children.Add(Ui.Label($"Message {row.Source.Sequence}", "signal"));
                sheet.Form.Children.Add(new SelectableTextBlock { Text = row.Source.Content, TextWrapping = TextWrapping.Wrap });
            }
        if (!await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token) || !canResume || _closing || _current != chat ||
            _gateway != owner || room.Posting) return;
        if (room.Held is not { CanResume: true } current || current.HoldId != hold ||
            !reviewed.Group.Members.SequenceEqual(current.Group.Members) ||
            !reviewed.QueuedInputSequences.SequenceEqual(current.QueuedInputSequences))
            throw new InvalidOperationException("The group queue changed during review. Check it again before continuing.");
        room.Posting = chat.Busy = true;
        try
        {
            int resumed = await owner.ResumeGroupAsync(id, hold, _lifetime.Token);
            if (resumed != reviewed.Queued)
                throw new InvalidDataException("The gateway reported a different queue length. Review the group history.");
        }
        finally
        {
            room.Posting = chat.Busy = false;
            if (!_closing && owner == _gateway) RefreshActiveGroup();
        }
    }
}
