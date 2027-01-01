using Avalonia.Input;
using Avalonia.Interactivity;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly InputEdits _historyEdits = [];

    internal bool CanBrowseInput(ChatViewModel chat) =>
        chat == _current && !_closing && !_checkingClose && _gateway == null && _live?.Chat != chat &&
        chat.HasComposer && chat.CanPost && !chat.Remote && !chat.IsGroup && !chat.RunsLocalModel &&
        !chat.HasBrowser && !chat.HasReplyTarget && !chat.Busy && !chat.BusyDraft && !chat.Submitting && !chat.WorkingElsewhere &&
        !chat.DraftConflict && !SideDraft(chat.Draft) && chat.LocalQueue.Count == 0 && chat.QueuePermit == null &&
        chat.SavingInput is not { IsCompleted: false } && chat.Id is { } id && !_host.ChatInUse(id) &&
        _questions.CurrentCount != 0 && !OwnedWindows.Any(w => w.IsVisible);

    internal RecalledInput? ReadInput(ChatViewModel chat, bool newer)
    {
        chat.HistoryEdits = _historyEdits;
        return _host.RecallInput(chat.Id!, chat.Recalling?.Sequence ?? 0, newer, chat.Draft);
    }

    private async Task SendRecalledAsync(ChatViewModel chat, RecalledInput recall)
    {
        if (chat.Fast != null || chat.Reasoning != null)
        {
            chat.Warning = "History uses the ordinary model. Clear Fast and reasoning selections before sending.";
            return;
        }
        if (!CanBrowseInput(chat) || chat.NeedsProviderReview)
        {
            chat.Warning = "Use an idle private chat with its ordinary model. Return to your draft to review pending changes.";
            return;
        }
        var text = chat.EditorText;
        if (IsSavedGoalControl(text))
        {
            chat.Warning = GoalContractHint;
            return;
        }
        if (HoldNewWork(chat)) return;
        _host.CheckRecall(chat.Id!, text, recall);
        if (!TrySaveEditor(chat)) return;
        // A null submitted draft leaves both the regular draft and its attachments intact.
        // Never reinterpret the visible text as a command, a workspace expansion or a queue item.
        await RunLocalTurnsAsync(chat, new ChatMessage("user", text), recall: recall);
    }
}

public sealed partial class ChatView
{
    internal InputPosition Position => new(Composer.SelectionStart, Composer.SelectionEnd, Composer.CaretIndex);

    private void ResetInputUndo()
    {
        // Ctrl+Z must not copy a recalled command edit into the normal interpreter or another tab.
        if (!Composer.IsUndoEnabled) return;
        Composer.IsUndoEnabled = false;
        Composer.IsUndoEnabled = true;
    }

    private bool NavigateInput(KeyEventArgs e)
    {
        if (_chat is not { } chat || e.Key is not (Key.Up or Key.Down) ||
            e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Alt) || chat.Busy || chat.Submitting)
            return false;
        bool newer = e.Key == Key.Down;
        var text = Composer.Text ?? "";
        if (text != chat.EditorText || !chat.BrowsingInput && (newer ||
            e.KeyModifiers == KeyModifiers.None && !string.IsNullOrWhiteSpace(text))) return false;
        if (e.KeyModifiers == KeyModifiers.None && chat.BrowsingInput)
        {
            int caret = Math.Clamp(Composer.CaretIndex, 0, text.Length);
            if (Composer.SelectionStart != Composer.SelectionEnd ||
                (newer ? text.AsSpan(caret) : text.AsSpan(0, caret)).ContainsAny('\n', '\r')) return false;
        }
        try
        {
            if (!Owner.CanBrowseInput(chat)) return newer && (e.Handled = ReturnToDraft());
            var next = Owner.ReadInput(chat, newer);
            if (next != null || newer) MoveToInput(chat, next);
            else if (!chat.BrowsingInput) return false;
        }
        catch (Exception ex) { chat.Warning = Ui.Error(ex); }
        return e.Handled = true;
    }

    private void MoveToInput(ChatViewModel chat, RecalledInput? next)
    {
        var position = chat.MoveInput(next, Position);
        ResetBusyInput();
        Composer.Focus();
        Composer.CaretIndex = position.Caret;
        Composer.SelectionStart = position.Start;
        Composer.SelectionEnd = position.End;
    }

    internal bool ReturnToDraft()
    {
        if (_chat is not { BrowsingInput: true, Busy: false, Submitting: false } chat) return false;
        try { MoveToInput(chat, null); }
        catch (Exception ex) { chat.Warning = Ui.Error(ex); }
        return true;
    }

    private void BackToDraft(object? sender, RoutedEventArgs e) => ReturnToDraft();
}
