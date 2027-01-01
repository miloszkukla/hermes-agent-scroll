using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task RewindAsync(ChatViewModel chat, RewindCommand command)
    {
        if (chat.Id is not { } id || chat != _current || !chat.HasComposer || chat.IsGroup || chat.WorkingElsewhere ||
            chat.Busy || chat.Submitting || chat.Removed)
            throw new InvalidOperationException("Choose a private, idle chat with saved prompts.");
        if (chat.RunsLocalModel)
            throw new InvalidOperationException("Stop the local model before revisiting an earlier prompt.");
        if (chat.Remote)
        {
            await RewindGatewayAsync(chat, command);
            return;
        }

        var host = _host;
        var token = _lifetime.Token;
        chat.Submitting = true;
        try
        {
            PromptSelection? selection;
            if (command.Number is { } number)
                selection = await Task.Run(() => host.Store.SelectPrompt(id, number, token), token);
            else
                selection = await ChoosePromptAsync(host, chat, id, token);
            if (selection == null || !Current()) return;
            string draft = selection.IsMixture ? selection.Message.Content : EditablePrompt(selection.Message.Content);
            if (!command.Fork && command.Number is null or > 0)
            {
                string? edit = await ReviewPromptAsync(selection, draft, token);
                if (edit == null || !Current()) return;
                draft = edit;
            }
            await OpenPromptBranchAsync(host, chat, selection, draft);
        }
        finally { chat.Submitting = false; }

        bool Current() => host == _host && _current == chat && !_closing && chat.Id == id && _gateway == null;
    }

    private async Task<PromptSelection?> ChoosePromptAsync(AgentHost host, ChatViewModel chat, string id, CancellationToken token)
    {
        var cursors = new Stack<long>();
        long cursor = 0;
        while (true)
        {
            var page = await Task.Run(() => host.Store.PromptHistory(id, cursor, 12, token), token);
            if (host != _host || _current != chat || _closing || chat.Id != id) return null;
            if (page.Prompts.Count == 0) throw new InvalidOperationException("There are no earlier prompts in this chat.");
            var dialog = new Sheet("Rewind to a prompt", null, 675, 660);
            dialog.Form.Children.Add(Ui.Label($"Choose a prompt to edit before opening a new branch. All {page.Total:N0} original prompts stay here.", "muted"));
            PromptPreview? selected = null;
            int direction = 0;
            foreach (var prompt in page.Prompts)
            {
                var files = prompt.HasAttachments ? "    /    Attachments" : "";
                AddPromptChoice(dialog, prompt.Number, $"{prompt.Timestamp.ToLocalTime():g}{files}", prompt.Snippet,
                    () => selected = prompt);
            }
            if (page.HasOlder)
                dialog.Actions.Children.Insert(0, Ui.Button("Older prompts", (_, _) => { direction = -1; dialog.Close(); }, "outline"));
            if (cursors.Count > 0)
                dialog.Actions.Children.Insert(0, Ui.Button("Newer prompts", (_, _) => { direction = 1; dialog.Close(); }, "outline"));
            await dialog.OpenAsync(this, token: token);
            if (_closing || host != _host || chat != _current) return null;
            if (selected != null) return await Task.Run(() => host.Store.SelectPrompt(id, selected, token), token);
            if (direction == 0) return null;
            if (direction < 0)
            {
                cursors.Push(cursor);
                cursor = page.Prompts[^1].Sequence;
            }
            else cursor = cursors.Pop();
        }
    }

    private static void AddPromptChoice(Sheet dialog, int number, string detail, string text, Action select)
    {
        var preview = Ui.Label(string.IsNullOrWhiteSpace(text) ? "Attachment only" : text.ReplaceLineEndings(" "));
        preview.MaxLines = 2;
        preview.TextTrimming = TextTrimming.CharacterEllipsis;
        var label = Ui.Label($"Prompt {number}    /    {detail}", "signal");
        var panel = new StackPanel { Spacing = 6, Children = { label, preview } };
        var button = new Button
        {
            Classes = { "row" }, Padding = new Thickness(12, 9), Content = panel,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Avalonia.Automation.AutomationProperties.SetName(button, $"Select prompt {number}");
        button.Click += (_, _) => { select(); dialog.Close(); };
        dialog.Form.Children.Add(button);
    }

    private async Task<string?> ReviewPromptAsync(PromptSelection prompt, string initial, CancellationToken token)
    {
        var dialog = new Sheet("Edit earlier prompt", "Open draft", 660, 600);
        var editor = Ui.Input(initial, "Earlier prompt", 9);
        var files = prompt.Message.Attachments ?? [];
        dialog.Form.Children.Add(Ui.Label($"Prompt {prompt.Number} of {prompt.Total}", "signal"));
        dialog.Form.Children.Add(Ui.Label("The new branch will include the conversation before this prompt. Your original chat, current draft and files on disk stay unchanged.", "muted"));
        dialog.Form.Children.Add(editor);
        if (prompt.IsMixture)
            dialog.Form.Children.Add(Ui.Label("This is a Mixture of Agents question. The new draft will keep /moa and require two new reviews.", "signal"));
        if (files.Count > 0)
            dialog.Form.Children.Add(Ui.Label("Saved attachments  ·  " + string.Join(", ", files.Select(file => file.Name))));
        if (AttachedContext.IsExpanded(prompt.Message.Content))
            dialog.Form.Children.Add(Ui.Label("Only the editable references are restored. You can review current file contents before sending.", "muted"));
        dialog.Form.Children.Add(Ui.Label("Review your draft in the composer before sending. No model request will be made.", "muted"));
        dialog.Save = () =>
        {
            if (string.IsNullOrWhiteSpace(editor.Text) && files.Count == 0)
                throw new InvalidOperationException("Enter a prompt or cancel the edit.");
            return Task.CompletedTask;
        };
        return await dialog.OpenAsync(this, editor, token) ? editor.Text ?? "" : null;
    }

    // A restored slash-prefixed message is text. It must not be interpreted as a permission or command.
    private static string LiteralDraft(string text) => text.TrimStart().StartsWith('/')
        ? text.Insert(text.Length - text.TrimStart().Length, "/") : text;

    private async Task EditPromptAsync(ChatViewModel chat, ChatMessage message)
    {
        if (chat.Busy || chat.Submitting || chat.Id is not { } id || !chat.HasComposer || chat.RunsLocalModel) return;
        var host = _host;
        var token = _lifetime.Token;
        chat.Submitting = true;
        try
        {
            var selection = await Task.Run(() => host.Store.SelectPromptBySequence(id, message.Sequence, token), token);
            await OpenPromptBranchAsync(host, chat, selection,
                selection.IsMixture ? selection.Message.Content : EditablePrompt(selection.Message.Content));
        }
        finally { chat.Submitting = false; }
    }

    private async Task RetryPromptAsync(ChatViewModel chat, ChatMessage prompt)
    {
        if (chat.Id is not { } id || chat.Busy || chat.Submitting) return;
        var host = _host;
        var token = _lifetime.Token;
        chat.Submitting = true;
        try
        {
            var selection = await Task.Run(() => host.Store.SelectPrompt(id, -1, token), token);
            if (selection.Message.Sequence != prompt.Sequence || selection.Message.Content != prompt.Content ||
                !(selection.Message.Attachments ?? []).SequenceEqual(prompt.Attachments ?? []))
                throw new InvalidOperationException("The last prompt changed. Review the conversation before retrying.");
            await OpenPromptBranchAsync(host, chat, selection, prompt.Content, retry: true);
        }
        finally { chat.Submitting = false; }
    }

    private async Task OpenPromptBranchAsync(AgentHost host, ChatViewModel source, PromptSelection selection,
        string text, bool retry = false)
    {
        if (_current != source || host != _host || _closing || _gateway != null || selection.SessionId != source.Id ||
            source.Busy || source.Archived || source.Removed) return;
        var files = selection.Message.Attachments?.ToArray() ?? [];
        string draft = selection.IsMixture ? "/moa -- " + text : LiteralDraft(text);
        SavedInputs.Validate(new("chat", selection.SessionId, draft, files, false));
        await SaveDraftAsync(source);
        if (_current != source || host != _host || _closing || _gateway != null || source.Busy || !source.HasComposer) return;
        if (retry && HoldNewWork(source)) return;
        var (branch, _) = host.BranchForRewind(selection, draft);
        if (files.Length != 0)
            SavedInputs.Save(host.Profile, "local", [new("chat", branch.Id, "", files, false)]);
        await OpenAsync(branch.Id);
        var child = _current;
        if (_closing || host != _host || _gateway != null || child.Id != branch.Id || child.Draft != draft ||
            child.DraftConflict || !child.Files.SequenceEqual(files)) return;
        if (!retry || selection.IsMixture)
        {
            Chat.Composer.Focus();
            Chat.Composer.CaretIndex = draft.Length;
            if (selection.IsMixture) child.ShowNotice("Review this /moa question again to ask the advisors. Nothing was sent.");
            else if (draft != text) child.Warning = "The extra slash keeps this message as text. Remove it only to run a command.";
            return;
        }
        if (child.NeedsProviderReview || host.ReviewProvider(branch.Id).NeedsConfirmation)
        {
            child.NeedsProviderReview = true;
            await ChooseModelAsync();
            return;
        }
        if (!child.CanPost || child.Busy || child.Archived || child.Removed || child.LocalQueue.Count != 0) return;
        host.ValidateModel(child.Model);
        await RunLocalTurnsAsync(child, new("user", text, Attachments: files), draft);
    }
}
