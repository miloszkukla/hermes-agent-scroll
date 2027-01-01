using System.Text;
using Avalonia.Controls;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static bool ComposeCommand(ReadOnlySpan<char> line) =>
        Matches(line, "/prompt") || Matches(line, "/compose");

    internal async Task ComposeAsync(ChatViewModel chat, bool fromCommand = false)
    {
        if (chat != _current || _closing || _checkingClose || chat.Submitting) return;
        if (chat.BrowsingInput)
        {
            chat.Warning = "Return to your draft before opening the prompt editor.";
            return;
        }
        if (!chat.HasComposer || chat.IsGroup || chat.DraftConflict || chat.SavingInput is { IsCompleted: false })
        {
            chat.Warning = "Use an available direct chat. Resolve any draft conflict or pending queue change first.";
            return;
        }

        var host = _host;
        var codex = chat.Codex;
        var client = _gateway;
        var id = chat.Id;
        var model = chat.Model;
        var workspace = chat.Workspace;
        var files = chat.Files.ToArray();
        var original = chat.Draft;
        if (!fromCommand) await SaveDraftAsync(chat);
        var saved = chat.SavedText;
        string initial = original;
        if (fromCommand)
        {
            string line = original.TrimStart();
            int offset = line.StartsWith("/prompt", StringComparison.OrdinalIgnoreCase) ? 7 : 8;
            initial = line.Length > offset ? line[(offset + 1)..] : "";
        }
        else if (initial.TrimStart().StartsWith("//", StringComparison.Ordinal))
            initial = initial.Remove(initial.IndexOf('/'), 1);

        bool CanSend() => codex == null && chat.CanPost && !chat.Busy && !chat.Submitting && chat.LocalQueue.Count == 0 &&
            (client == null ? !host.Pause.IsPaused : client.IsConnected);
        bool Current() => !_closing && _current == chat && _host == host && _gateway == client && chat.Id == id &&
            chat.Codex == codex && chat.Model == model && chat.Workspace == workspace && chat.HasComposer && !chat.DraftConflict &&
            chat.SavedText == saved && chat.Draft == original && chat.Files.SequenceEqual(files) &&
            chat.SavingInput is not { IsCompleted: false };
        if (!Current()) return;

        var sheet = new Sheet("Compose a prompt", "Use draft", 790, 622);
        var editor = Ui.Input(initial, "Write your prompt here", 14);
        editor.FontFamily = Ui.Font("MonoFont");
        editor.CaretIndex = initial.Length;
        var statistics = Ui.Label("", "muted");
        sheet.Form.Children.Add(Ui.Label(chat.Title, "section"));
        sheet.Form.Children.Add(editor);
        sheet.Form.Children.Add(statistics);
        void Count()
        {
            string text = editor.Text ?? "";
            statistics.Text = Ui.Quantity(text.Length, "character") + "   ·   " +
                Ui.Quantity(text.Count(c => c == '\n') + 1, "line") + "   ·   " + Ui.Quantity(files.Length, "attachment");
        }
        Count();
        editor.TextChanged += (_, _) => Count();
        var sending = CanSend();
        sheet.Form.Children.Add(Ui.Label(codex != null
            ? "Use draft to return to the Codex composer. Review and send plain text there."
            : sending
            ? "Use draft to keep editing. Send now follows the usual file and provider checks. A leading slash is literal."
            : "Keep editing while the conversation is busy or paused. Use draft leaves the message unsent. A leading slash is literal.", "muted"));

        string? applied = null;
        bool dispatch = false;
        bool compare = false;
        Button? sendButton = null;
        void Apply(bool send)
        {
            string text = editor.Text ?? "";
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Enter a prompt or cancel to keep your original draft.");
            if (!Current() || send && !CanSend())
                throw new InvalidOperationException("The chat or its draft changed. Copy your edits before closing and reopen the editor.");
            if (IsSavedGoalControl(text)) throw new ArgumentException(GoalContractHint);
            if (text.TrimStart().StartsWith('/')) text = text.Insert(text.IndexOf('/'), "/");
            if (text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > 4 * 1024 * 1024)
                throw new ArgumentException("Remove null characters and keep the prompt within 4 MiB.");
            if (!chat.Remote)
            {
                if (id == null)
                {
                    FreshDraft.Save(host.Profile, text, workspace, saved);
                    chat.SavedWorkspace = workspace;
                }
                else if (host.Store.Get(id) is not { Archived: false, ApiManaged: false } row || row.Workspace != workspace)
                    throw new InvalidOperationException("The saved conversation changed. Copy your edits before closing.");
                else if (!compare && !host.Store.TrySaveDraft(id, saved ?? "", text))
                {
                    compare = true;
                    if (sendButton != null) sendButton.IsVisible = false;
                    sheet.Accept.Content = "Compare drafts";
                    throw new InvalidOperationException("Another client changed the saved draft. Compare both versions before choosing one. Nothing was sent.");
                }
                if (!compare) chat.SavedText = text;
            }
            chat.DraftConflict = compare;
            chat.Warning = compare ? DraftChangedElsewhere : null;
            applied = chat.Draft = text;
            dispatch = send && !compare;
        }
        sheet.Save = () => { Apply(false); return Task.CompletedTask; };
        if (sending)
        {
            sendButton = Ui.Button("Send now", (_, _) =>
            {
                try { Apply(true); sheet.Close(true); }
                catch (Exception ex) { sheet.Fail(ex); }
            }, "outline");
            sheet.Actions.Children.Insert(1, sendButton);
        }
        if (!await sheet.OpenAsync(this, editor, _lifetime.Token) || applied == null || _closing || _current != chat ||
            _host != host || _gateway != client || chat.Id != id || chat.Draft != applied) return;
        if (compare)
        {
            await CompareDraftsAsync(chat);
            return;
        }
        Chat.Composer.Focus();
        Chat.Composer.CaretIndex = applied.Length;
        if (dispatch && CanSend() && chat.HasComposer && chat.Model == model && chat.Workspace == workspace &&
            chat.Files.SequenceEqual(files)) await SendComposerAsync(direct: false);
    }
}
