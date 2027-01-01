using Avalonia.Controls;
using Avalonia.Input;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal BusyInputMode BusyMode(ChatViewModel chat) =>
        chat.HasComposer && !chat.Remote && !chat.IsGroup && !chat.RunsLocalModel && _gateway == null &&
        _live?.Chat != chat && !chat.HasBrowser && !chat.HasReasoning ? _host.BusyInput.Current : BusyInputMode.Default;

    private Task BusyCommandAsync(ChatViewModel chat, string text)
    {
        if (_current != chat || _closing || _checkingClose || _gateway != null || _live?.Chat == chat || chat.HasBrowser ||
            !chat.HasComposer || chat.Remote || chat.IsGroup || chat.RunsLocalModel || chat.PastedInput ||
            chat.Files.Count != 0 || !chat.CanPost || chat.Submitting)
        {
            chat.Warning = BusyInputSettings.PrivateOnly;
            return Task.CompletedTask;
        }
        if (_questions.CurrentCount == 0 || OwnedWindows.Any(window => window.IsVisible))
        {
            chat.Warning = BusyInputSettings.IdleOnly;
            return Task.CompletedTask;
        }
        var mode = BusyInputSettings.Parse(text[5..]);
        if (mode is { } choice)
        {
            if (chat.Busy || _open.Values.Any(c => c.Busy))
            {
                chat.Warning = BusyInputSettings.IdleOnly;
                return Task.CompletedTask;
            }
            _host.BusyInput.Select(choice);
            PrimaryPane.RefreshBusyHint();
            _rightPane?.RefreshBusyHint();
        }
        chat.Draft = "";
        chat.ShowNotice("Busy input · " + BusyInputSettings.Describe(_host.BusyInput.Current) +
            ". " + (chat.HasReasoning ? "Busy input is inactive for reviewed reasoning. Use /reasoning reset to re-enable it." :
                BusyInputSettings.Usage));
        return Task.CompletedTask;
    }

    private bool CanStartBusyDraft(ChatViewModel chat)
    {
        if (!chat.BusyDraft) return true;
        if (_current != chat || _live?.Chat == chat || _gateway != null || chat.Remote || chat.RunsLocalModel || chat.HasBrowser ||
            chat.IsGroup || chat.WorkingElsewhere || chat.DraftConflict || chat.Files.Count != 0 ||
            !BusyInputSettings.Plain(chat.Draft) || chat.Id is not { } id || _host.ChatInUse(id) ||
            _host.Store.QueuedInputs(id).Count != 0 || _questions.CurrentCount == 0 || OwnedWindows.Any(w => w.IsVisible))
        {
            chat.Warning = "Review held work before sending. Use a new private prompt for commands or attachments.";
            return false;
        }
        return true;
    }

    internal async Task BusyEnterAsync(ChatViewModel chat, BusyInputTurn.Review? review, string draft)
    {
        if (_current != chat || _closing || _checkingClose) return;
        const string kept = "Only freshly typed plain text can use this turn. Your draft was kept.";
        if (!chat.Busy || chat.Submitting || !chat.CanSteer || !chat.CanPost ||
            chat.Draft != draft || chat.DraftConflict || chat.WorkingElsewhere || chat.Files.Count != 0 ||
            chat.PastedInput || !BusyInputSettings.Plain(draft) || _questions.CurrentCount == 0 ||
            OwnedWindows.Any(w => w.IsVisible) || chat.Turn is not { IsCancellationRequested: false } turn ||
            chat.BusyInput is not { } busy || busy.Mode != BusyMode(chat) || chat.Steering != busy.Steering ||
            chat.Id is not { } id || _host.Store.Get(id) is not { Archived: false, ApiManaged: false })
        {
            chat.Warning = kept;
            return;
        }
        if (HoldNewWork(chat)) return;
        ReloadLocalQueue(chat);
        if (busy.Mode == BusyInputMode.Steer && (chat.LocalQueue.Count != 0 || chat.Fast != null))
        {
            chat.Warning = "Use explicit controls to review the queue or steer a fast turn. Your draft was kept.";
            return;
        }

        Task? action = null;
        busy.TryAdmit(review, () =>
        {
            if (_current != chat || chat.Draft != draft || chat.Turn != turn || turn.IsCancellationRequested ||
                _host.Pause.IsPaused) return;
            switch (busy.Mode)
            {
                case BusyInputMode.Queue:
                    action = QueueLocalDraftAsync(chat);
                    break;
                case BusyInputMode.Steer:
                    action = SteerAsync();
                    break;
                case BusyInputMode.Interrupt:
                    if (!busy.Steering.TryCloseForInterrupt()) return;
                    chat.QueuePermit = null;
                    UpdateLocalQueueLabel(chat);
                    chat.ShowNotice("Stop requested. After this turn ends, review your draft and choose Send.");
                    action = Task.WhenAll(turn.CancelAsync(), SaveDraftAsync(chat));
                    break;
            }
        });
        if (action == null) chat.Warning = kept;
        else await action;
    }
}

public sealed partial class ChatView
{
    private BusyInputTurn.Review? _typing;
    private string? _expectedText;

    internal void RefreshBusyHint()
    {
        var mode = _chat != null && TopLevel.GetTopLevel(this) is MainWindow window
            ? window.BusyMode(_chat) : BusyInputMode.Default;
        BusyHint.IsVisible = mode != BusyInputMode.Default;
        if (!BusyHint.IsVisible) return;
        string key = Owner.SendOnEnter ? "Enter" : "Ctrl+Enter";
        BusyHint.Text = _chat is { BusyDraft: true, Busy: false, LocalQueue.Count: > 0 } ? "Your draft is here. Review the held queue before sending." :
            _chat is { BusyDraft: true, Busy: false } ? "Review this draft and choose Send. It uses the configured speed and reasoning." :
            $"During a reply · {key} · {BusyInputSettings.Describe(mode)}";
    }

    private void ResetBusyInput()
    {
        _typing = null;
        _expectedText = null;
    }

    // Only keyboard text started in an empty composer can select a busy action.
    // A changed buffer, a paste or a later physical turn invalidates the review.
    private void BusyTyping(object? sender, TextInputEventArgs e)
    {
        if (_chat is not { Busy: true, CanSteer: true, BusyInput: { } active, PastedInput: false, BrowsingInput: false } ||
            string.IsNullOrEmpty(e.Text)) return;
        var text = Composer.Text ?? "";
        if (text.Length == 0) _typing = active.Begin();
        else if (_expectedText != text) _typing = null;
        if (_typing == null) return;
        int start = Math.Min(Composer.SelectionStart, Composer.SelectionEnd);
        int end = Math.Max(Composer.SelectionStart, Composer.SelectionEnd);
        if (start < 0 || end > text.Length) { ResetBusyInput(); return; }
        _expectedText = text.Remove(start, end - start).Insert(start, e.Text);
    }

    private void BusyEditing(KeyEventArgs e)
    {
        if (e.Key is not (Key.Back or Key.Delete) || e.KeyModifiers != KeyModifiers.None ||
            _typing == null || _expectedText == null || _expectedText != Composer.Text) return;
        int start = Math.Min(Composer.SelectionStart, Composer.SelectionEnd);
        int end = Math.Max(Composer.SelectionStart, Composer.SelectionEnd);
        if (start == end)
        {
            if (e.Key == Key.Back) start--;
            else end++;
        }
        if (start >= 0 && end <= _expectedText.Length)
            _expectedText = _expectedText.Remove(start, end - start);
    }

    private bool HandleBusyEnter(ChatViewModel chat)
    {
        if (chat.BrowsingInput) return chat.Busy;
        if (MainWindow.IsOperatorCommand(chat.Draft))
        {
            if (!chat.BusyDraft && chat.BusyInput == null) return false;
            if (chat.Busy && !chat.PastedInput && chat.Draft == _expectedText &&
                chat.BusyInput?.TryAdmit(_typing, () => Owner.Run(Owner.SendAsync)) == true) return true;
            chat.Warning = "Type the command again for the current turn. Your draft was kept.";
            return true;
        }
        if (chat.BusyDraft && !chat.Busy)
        {
            chat.Warning = "That turn has ended. Review your draft and choose Send to start a new turn.";
            return true;
        }
        if (!chat.Busy) return false;
        if (Owner.BusyMode(chat) == BusyInputMode.Default || string.IsNullOrWhiteSpace(chat.Draft)) return true;
        var draft = chat.Draft;
        var review = draft == _expectedText ? _typing : null;
        Owner.Run(() => Owner.BusyEnterAsync(chat, review, draft));
        return true;
    }
}
