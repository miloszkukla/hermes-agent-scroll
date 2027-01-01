using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static (string Kind, string Id) DraftKey(ChatViewModel chat) => chat.RoomId != null
        ? ("room", chat.RoomId)
        : chat.Id != null ? ("chat", chat.Id) : ("new", "");

    private string DraftScope => _gateway?.ConnectionScope ?? "local";

    private const string DraftChangedElsewhere =
        "Another window changed this draft. Compare the two versions before continuing.";

    private bool TrySaveEditor(ChatViewModel chat)
    {
        if (IsSavedGoalControl(chat.Draft))
        {
            chat.Warning = GoalContractHint;
            return false;
        }
        if (LiveReplyShare.ContainsInvitation(chat.Draft))
        {
            chat.Warning = LiveInputHint;
            return false;
        }
        if (!_host.Store.TrySaveDraft(chat.Id!, chat.SavedText ?? "", chat.Draft))
        {
            chat.DraftConflict = true;
            chat.Warning = DraftChangedElsewhere;
            return false;
        }
        chat.SavedText = chat.Draft;
        chat.DraftConflict = false;
        if (chat.Warning == DraftChangedElsewhere) chat.Warning = null;
        return true;
    }

    internal async Task CompareDraftsAsync(ChatViewModel chat)
    {
        if (chat.Remote || chat.ApiManaged || chat.Id is not { } id || !chat.DraftConflict) return;
        var host = _host;
        if (host.Store.Get(id)?.Draft is not { } saved)
        {
            MarkRemoved(chat);
            await RecoverDraftAsync(chat, id);
            return;
        }
        var mine = chat.Draft;
        var sheet = new Sheet("Compare drafts", "Use mine", 620, 560);
        sheet.Form.Children.Add(Ui.Label("Choose which text to keep for this conversation. Your attachments stay in this window. Nothing will be sent.", "muted"));
        void Preview(string heading, string text)
        {
            sheet.Form.Children.Add(Ui.Label(heading, "section"));
            sheet.Form.Children.Add(text.Length == 0 ? Ui.Label("Empty draft", "muted") : new SelectableTextBlock
            {
                Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
        }
        Preview("This window", mine);
        sheet.Form.Children.Add(new Separator());
        Preview("Saved draft", saved);
        void Apply(string choice)
        {
            if (host != _host || chat.Id != id || chat.Draft != mine ||
                !host.Store.TrySaveDraft(id, saved, choice))
                throw new InvalidOperationException("The draft changed again. Close this comparison and reopen it to see the latest text.");
            chat.SavedText = chat.Draft = choice;
            chat.DraftConflict = false;
            chat.Warning = null;
        }
        var useSaved = Ui.Button("Use saved", (_, _) =>
        {
            try { Apply(saved); sheet.Close(true); }
            catch (Exception ex) { sheet.Fail(ex); }
        }, "outline");
        sheet.Actions.Children.Insert(1, useSaved);
        sheet.Save = () => { Apply(mine); return Task.CompletedTask; };
        await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
    }

    private async Task RecoverDraftAsync(ChatViewModel chat, string id)
    {
        var host = _host;
        var review = new Sheet("Recover draft", "Move to new chat", 620, 480);
        review.Form.Children.Add(Ui.Label("The original chat was deleted. Move just the unsent text and attachments to a new private chat on this device. Nothing will be sent.", "muted"));
        review.Form.Children.Add(new SelectableTextBlock { Text = chat.Draft, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        foreach (var file in chat.Files) review.Form.Children.Add(Ui.Label(file.Name, "section"));
        string? recovered = null;
        review.Actions.Children.Insert(0, Ui.Button("Discard", (_, _) => review.Close(true), "danger"));
        review.Save = () =>
        {
            if (host != _host || _current != chat || chat.Id != id) throw new InvalidOperationException("The selected chat changed.");
            var row = host.CreateChat("Recovered draft");
            host.Store.SaveDraft(row.Id, chat.Draft);
            if (chat.Files.Count != 0)
                SavedInputs.Save(host.Profile, "local", [new("chat", row.Id, "", chat.Files.ToArray(), false)]);
            recovered = row.Id;
            return Task.CompletedTask;
        };
        if (!await review.OpenAsync(this, review.Cancel, _lifetime.Token) || host != _host || _current != chat) return;
        chat.SavedText = chat.Draft = "";
        chat.DraftConflict = false;
        chat.Files.Clear();
        chat.Browser = null;
        _open.Remove(id);
        ForgetTab(id);
        if (recovered != null) await OpenAsync(recovered);
        else if (_current == chat) await FreshAsync();
    }

    private void RestoreInput(ChatViewModel chat)
    {
        if (chat.DraftChecked || chat.ApiManaged) return;
        chat.DraftChecked = true;
        chat.SavedText = chat.Draft;
        if (!chat.Remote && chat.Id == null && chat.Draft.Length > 0)
            RestoreFolder(chat, FreshDraft.ReadLocation(_host.Profile, chat.Draft));
        chat.SavedWorkspace = chat.Workspace;
        if (chat.Files.Count != 0 || chat.Remote && chat.Draft.Length > 0) return;
        try
        {
            var (kind, id) = DraftKey(chat);
            if (SavedInputs.Take(_host.Profile, DraftScope, kind, id) is not { } saved) return;
            if (chat.Remote) chat.Draft = saved.Text;
            else if (chat.Id == null)
            {
                RestoreFolder(chat, chat.Draft.Length == 0 || chat.Workspace == saved.Workspace ? saved.Workspace : null);
                chat.SavedWorkspace = chat.Workspace;
            }
            foreach (var file in saved.Files) chat.Files.Add(file);
            if (saved.Unconfirmed)
                chat.Warning = "Recovered an unconfirmed submission. Check the conversation before sending again.";
        }
        catch (Exception ex)
        {
            chat.Warning = "Could not reopen the saved draft. " + Ui.Error(ex);
        }
    }

    private static void RestoreFolder(ChatViewModel chat, string? workspace)
    {
        if (workspace != null && (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace)))
        {
            chat.Warning = "The draft’s folder is unavailable. Choose a project before using its files.";
            workspace = null;
        }
        chat.Workspace = workspace;
    }

    private IEnumerable<ChatViewModel> DraftChats() => _open.Values
        .Concat(_rooms.Values.Select(room => room.Chat))
        .Append(_current).Append(_fresh).Append(OtherPane?.DataContext as ChatViewModel)
        .OfType<ChatViewModel>().Distinct();

    private SavedInput SnapshotInput(ChatViewModel chat)
    {
        var (kind, id) = DraftKey(chat);
        bool unconfirmed = chat.Submitting || chat.Id != null && _submissions.ContainsKey(chat.Id) ||
            chat.RoomId != null && _rooms.GetValueOrDefault(chat.RoomId)?.PendingId != null;
        return new SavedInput(kind, id, chat.Remote && !SideDraft(chat.Draft) ? chat.Draft : "", chat.Files.ToArray(), unconfirmed,
            !chat.Remote && chat.Id == null ? chat.Workspace : null);
    }

    private void DescribeHistoryEdits(Sheet sheet)
    {
        var entries = _historyEdits.ToArray();
        sheet.Form.Children.Add(Ui.Label(entries.Length == 1
            ? "Leaving discards one unsent edit to a recalled question. Your regular draft stays separate."
            : $"Leaving discards {entries.Length} unsent edits to recalled questions. Your regular drafts stay separate."));
        var selector = new ComboBox
        {
            ItemsSource = entries.Select((pair, i) => $"Edit {i + 1}  ·  message {pair.Key.Sequence}").ToArray(),
            SelectedIndex = 0
        };
        var preview = Ui.Input(entries[0].Value.Text, "Unsent history edit", 5);
        preview.IsReadOnly = true;
        preview.IsUndoEnabled = false;
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedIndex is >= 0 and var index) preview.Text = entries[index].Value.Text;
        };
        var section = Ui.Field("Question", selector);
        section.Children.Add(preview);
        sheet.Form.Children.Add(new Expander
        {
            Header = "Review and copy edits", Content = section,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        });
    }

    private Task<bool> CanDiscardHistoryEditsAsync()
    {
        foreach (var chat in DraftChats())
            if (chat.BrowsingInput) chat.RememberInput(ViewFor(chat)?.Position);
        if (_historyEdits.Count == 0) return Task.FromResult(true);
        var sheet = new Sheet("Unsent drafts", "Discard history edits", 560, 500);
        sheet.Cancel.Content = "Keep editing";
        DescribeHistoryEdits(sheet);
        return sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
    }

    private async Task<bool> CanLeaveDraftsAsync(bool disconnect = false)
    {
        var chats = DraftChats().ToArray();
        foreach (var chat in chats)
            if (chat.SavingInput is { } saving) await saving;
        foreach (var chat in chats) await SaveDraftAsync(chat);
        var pending = chats.Where(c => c.Files.Count != 0 || c.Remote && c.Draft.Length != 0 && !SideDraft(c.Draft)).ToArray();
        if (pending.Length == 0 && _historyEdits.Count != 0) return await CanDiscardHistoryEditsAsync();
        if (pending.Length == 0)
            return !disconnect || !chats.Any(c => c.Busy) ||
                await ConfirmAsync("Disconnect", "The gateway will keep running your active turns.", "Disconnect");

        var sheet = new Sheet("Unsent drafts", disconnect ? "Save and disconnect" : "Save and close", 590, 402);
        sheet.Cancel.Content = "Keep editing";
        sheet.Actions.Children.Insert(0, Ui.Button("Discard", (_, _) => sheet.Close(true), "flat"));
        if (_historyEdits.Count != 0) DescribeHistoryEdits(sheet);
        sheet.Form.Children.Add(Ui.Label(_gateway == null
            ? "Local draft text is already saved. Keep unsent attachments on this device for the next time you open each chat?"
            : "Keep unsent text and attachments on this device for the next time you open each chat on this gateway? The gateway will keep running."));
        foreach (var chat in pending)
        {
            int files = chat.Files.Count;
            string description = files == 0 ? "Draft" : files == 1 ? "1 attachment" : $"{files} attachments";
            sheet.Form.Children.Add(Ui.Label($"{chat.Title}  ·  {description}", "section"));
        }
        sheet.Form.Children.Add(Ui.Label("Saved items are stored unencrypted in this profile until you reopen the chat. Nothing is sent.", "muted"));
        sheet.Save = () =>
        {
            SavedInputs.Save(_host.Profile, DraftScope, pending.Select(SnapshotInput));
            return Task.CompletedTask;
        };
        return await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
    }
}
