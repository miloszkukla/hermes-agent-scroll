using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task RewindGatewayAsync(ChatViewModel chat, RewindCommand command, bool retry = false)
    {
        if (_gateway is not { IsConnected: true } owner || chat.Id is not { } id || !chat.Remote || chat.IsGroup)
            throw new InvalidOperationException("Open a connected conversation before choosing an earlier prompt.");
        if (command.Fork)
            throw new InvalidOperationException("Use Branch from here on the earlier gateway reply to keep the original conversation.");
        if (!Idle() || chat.Submitting)
            throw new InvalidOperationException("Finish pending requests and clear the draft and attachments before rewinding a shared chat.");

        var token = _lifetime.Token;
        chat.Submitting = true;
        try
        {
            var target = owner.PendingRewind(id);
            if (target == null)
            {
                if (command.Number is { } number)
                {
                    target = await WithSnapshotAsync(callback => owner.PrepareRewindAsync(id, -number,
                        cancellationToken: token, beforeEvents: callback));
                    if (target == null) throw new InvalidOperationException("No matching active text prompt was found on the gateway.");
                }
                else
                {
                    var choices = await WithSnapshotAsync(callback => owner.PrepareRewindsAsync(id, token, callback));
                    if (!Selected()) return;
                    target = await ChooseGatewayPromptAsync(choices, token);
                    if (target == null) return;
                }
            }
            if (!Selected() || !Idle()) return;
            bool pending = target.Pending;
            var approval = new Sheet(pending ? "Check earlier rewind?" : "Rewind shared chat?",
                pending ? "Check original request" : "Rewind chat", 660, 570);
            approval.Form.Children.Add(Ui.Label($"Prompt {target.Number} of {target.Total}    /    {owner.ProfileId}", "signal"));
            approval.Form.Children.Add(Ui.Label(chat.Title, "section"));
            approval.Form.Children.Add(Ui.Label(pending
                ? target.Committed
                    ? "The gateway already acknowledged this rewind. Refresh the same conversation to recover the prompt."
                    : "The last rewind has an uncertain outcome. Ask the same gateway about that exact request. It could still take effect."
                : $"The gateway will remove {Ui.Quantity(target.TurnsBack, "turn")} from this shared conversation, starting with this prompt. Other connected clients will see the change. File edits and other actions will remain in effect."));
            approval.Form.Children.Add(new SelectableTextBlock
            {
                Text = target.Text, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.Font("MonoFont")
            });
            approval.Form.Children.Add(Ui.Label(retry && !pending
                ? "You will be asked separately before sending this prompt again."
                : "This restores an editable draft here. Nothing will be sent to a model.", "muted"));
            if (!await approval.OpenAsync(this, approval.Cancel, token)) return;
            if (!Selected() || !Idle()) throw new InvalidOperationException("The selected conversation or draft changed. Check its current state.");
            GatewayRewindResult result;
            try
            {
                result = await WithSnapshotAsync(callback => owner.RewindAsync(target, token, callback));
            }
            catch (Exception ex) when (target.Pending && !token.IsCancellationRequested)
            {
                chat.Warning = "The rewind still needs confirmation. Reconnect if needed, then use /undo to check the original request. " + Ui.Error(ex);
                return;
            }
            if (_gateway != owner || _closing || _open.GetValueOrDefault(id) != chat) return;
            string draft = LiteralDraft(result.Text);
            if (chat.Draft.Length != 0 || chat.Files.Count != 0)
            {
                await ShowTextAsync("Recovered prompt", result.Text);
                return;
            }
            chat.Draft = draft;
            chat.Warning = draft != result.Text ? "The extra slash keeps this message as text." : null;
            if (Selected())
            {
                RefreshHeader();
                Chat.Follow(true);
                Chat.Composer.Focus();
                Chat.Composer.CaretIndex = draft.Length;
            }
            else MarkUpdated(chat);
            await RefreshAsync();
            if (!retry || pending || !Selected() || !Idle(draft)) return;
            var submit = new Sheet("Retry this prompt?", "Send to gateway", 640, 490);
            submit.Form.Children.Add(Ui.Label($"{chat.Title}    /    {chat.Model ?? "Gateway model"}", "section"));
            submit.Form.Children.Add(Ui.Label("This starts a new turn on the connected gateway. Normal model and tool costs apply.", "muted"));
            submit.Form.Children.Add(new SelectableTextBlock { Text = result.Text, TextWrapping = TextWrapping.Wrap });
            if (await submit.OpenAsync(this, submit.Cancel, token) && Selected() && Idle(draft))
                await SubmitRemoteAsync(chat, result.Text);
        }
        finally { chat.Submitting = false; }

        bool Selected() => !_closing && _current == chat && _gateway == owner && owner.IsConnected && chat.Id == id;
        bool Idle(string draft = "") => !chat.Busy && !chat.Removed && !chat.Archived && chat.CanPost &&
            chat.Pending.Count == 0 && !chat.QueueHeld && !_submissions.ContainsKey(id) && !_corrections.ContainsKey(id) &&
            chat.Draft == draft && chat.Files.Count == 0;

        async Task<T> WithSnapshotAsync<T>(Func<Action<GatewaySnapshot>, Task<T>> read)
        {
            // Install the canonical state ahead of any subsequently delivered deltas, even in a background tab.
            Task? install = null;
            var result = await read(snapshot => install = InstallAsync(snapshot));
            if (install != null) await install;
            return result;

            async Task InstallAsync(GatewaySnapshot snapshot) => await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closing || _gateway != owner || chat.Id != id || snapshot.Id != id || _open.GetValueOrDefault(id) != chat) return;
                Apply(snapshot);
            });
        }
    }

    private async Task<GatewayRewind?> ChooseGatewayPromptAsync(IReadOnlyList<GatewayRewind> choices, CancellationToken token)
    {
        if (choices.Count == 0) throw new InvalidOperationException("The gateway has no eligible text prompts to rewind.");
        int page = 0;
        const int size = 12;
        while (true)
        {
            var dialog = new Sheet("Rewind shared chat", null, 680, 655);
            dialog.Form.Children.Add(Ui.Label("Choose a recent text prompt to review. A rewind changes this conversation for everyone. Unavailable and attachment turns cannot be selected.", "muted"));
            GatewayRewind? selected = null;
            int move = 0;
            foreach (var choice in choices.Skip(page * size).Take(size))
            {
                string preview = choice.Text.Length > 240 ? choice.Text[..240] + "…" : choice.Text;
                AddPromptChoice(dialog, choice.Number, Ui.Quantity(choice.TurnsBack, "turn") + " back", preview,
                    () => selected = choice);
            }
            if ((page + 1) * size < choices.Count)
                dialog.Actions.Children.Insert(0, Ui.Button("Older prompts", (_, _) => { move = 1; dialog.Close(); }, "outline"));
            if (page > 0)
                dialog.Actions.Children.Insert(0, Ui.Button("Newer prompts", (_, _) => { move = -1; dialog.Close(); }, "outline"));
            await dialog.OpenAsync(this, token: token);
            if (move == 0) return selected;
            page += move;
        }
    }

}
