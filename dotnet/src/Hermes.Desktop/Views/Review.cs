using Avalonia.Controls;
using Avalonia.Threading;
using Hermes.Application;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task LearnAsync(string? focus)
    {
        if (_current.Remote)
            throw new InvalidOperationException("Learning reviews are available in local agent chats.");
        var chat = _current;
        if (chat.Id is not { } id || chat.Empty || chat.Archived || chat.Busy)
            throw new InvalidOperationException("Choose a completed conversation before reviewing it.");
        if (_host.Settings.Access != AccessMode.Ask || !_host.Settings.Allows(Toolset.Memory | Toolset.Skills))
            throw new InvalidOperationException("Enable memory and skills and select Ask permissions to review and save suggestions.");
        if (!await ConfirmAsync("Learn from this chat",
            $"Send a limited excerpt to {_host.Settings.BaseUrl} for a separate review? Charges may apply. You decide which notes and skills to save.", "Review chat"))
            return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var host = _host;
        chat.Turn = stop;
        chat.Busy = true;
        chat.Activity = "Looking for reusable notes and skills…";
        try
        {
            var callbacks = new TurnCallbacks(Approve: (request, token) => ApproveAsync(chat, request, token),
                Usage: usage => Dispatcher.UIThread.Post(() => chat.AddUsage(usage)));
            var result = await Task.Run(() => host.LearnAsync(id, callbacks, focus, stop.Token), stop.Token);
            if (chat == _current) Status.Text = result.Message;
        }
        finally
        {
            chat.Turn = null;
            chat.Busy = false;
            chat.Activity = "";
        }
    }

    internal async Task CheckpointsAsync(bool latest, string? target = null)
    {
        if (_current.Remote)
            throw new InvalidOperationException("File checkpoints are available in local agent chats.");
        var chat = _current;
        if (chat.Id is not { } id || chat.Archived || chat.Busy)
            throw new InvalidOperationException("Select a completed conversation first.");
        var host = _host;
        var entries = host.Checkpoints(id);
        if (entries.Count == 0)
        {
            await ShowTextAsync("File checkpoints", "No file edits are available to undo in this chat. Hermes holds recent changes by write_file and patch in memory while this agent is open. Shell commands and edits outside Hermes are excluded.");
            return;
        }

        string? selected = latest ? entries[0].Id : null;
        if (target != null)
        {
            selected = entries.FirstOrDefault(e => e.Id == target)?.Id;
            if (selected == null && int.TryParse(target, out int index) && index > 0 && index <= entries.Count)
                selected = entries[index - 1].Id;
            if (selected == null) throw new InvalidOperationException("No matching checkpoint. Use /checkpoints to review available file edits.");
        }
        if (!latest)
        {
            var dialog = new Sheet("File checkpoints", null, 660, 570);
            bool history = false;
            dialog.Actions.Children.Insert(0, Ui.Button("File history", (_, _) => { history = true; dialog.Close(); }, "outline"));
            dialog.Form.Children.Add(Ui.Label("Select the first edit to undo. Hermes includes newer edits and shows the combined changes for confirmation.", "muted"));
            int position = 0;
            foreach (var entry in entries)
            {
                var choose = Ui.Button("Review undo", (_, _) =>
                {
                    selected = entry.Id;
                    dialog.Close();
                }, "outline");
                var panel = new StackPanel { Spacing = 6 };
                panel.Children.Add(Ui.Label($"#{++position}   ·   {entry.CreatedAt.ToLocalTime():g}", "signal"));
                panel.Children.Add(Ui.Label(entry.Description, "section"));
                panel.Children.Add(Ui.Label(string.Join(", ", entry.Paths), "muted"));
                dialog.Form.Children.Add(Ui.Columns(panel, choose, "*,Auto"));
            }
            await dialog.OpenAsync(this, token: _lifetime.Token);
            if (history && chat == _current && host == _host) await FileHistoryAsync();
        }
        if (selected == null || chat != _current || host != _host) return;
        var restored = await Task.Run(() => host.RestoreAsync(id, selected,
            (request, token) => ApproveAsync(chat, request, token), _lifetime.Token));
        if (restored.IsError) chat.Warning = restored.Content;
        else if (chat == _current)
        {
            HideInspector();
            Status.Text = restored.Content;
        }
    }
}
