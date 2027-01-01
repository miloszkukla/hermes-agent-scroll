using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    // A null selection means /undo or /rewind fork already opened the child. No desktop draft is written.
    private sealed record RewindEdit(PromptSelection? Selection, string Text, bool Mixture = false);

    private async Task RewindAsync(Conversation chat, SessionInfo source, RewindCommand command, CancellationToken token)
    {
        if (!CanReviewLocalInput || _editor?.RestoredSteering == true)
            throw new InvalidOperationException("Use an interactive terminal to edit earlier prompts.");
        if (source.Archived || source.ApiManaged)
            throw new InvalidOperationException("Choose an active private chat before rewinding.");

        PromptSelection selection;
        bool branch = command.Fork || command.Number < 0;
        if (command.Number is { } number)
            selection = _host.Store.SelectPrompt(source.Id, number, token);
        else
        {
            var picked = await PickPromptAsync(source.Id, token);
            if (picked == null) return;
            (selection, branch) = picked.Value;
        }

        token.ThrowIfCancellationRequested();
        if (selection.IsMixture) CheckMixtureInput(chat);
        string text = EditableText(AttachedContext.Original(selection.EditText));
        if (branch) OpenRewindBranch(chat, selection);
        else diagnostics.WriteLine($"Editing prompt {selection.Number}. A branch opens only when you submit the edit.");
        chat.ReferenceDraft = null;
        chat.Held = null;
        chat.Rewind = new(branch ? null : selection, text, selection.IsMixture);
        if (selection.IsMixture)
        {
            diagnostics.WriteLine("Keep the /moa -- prefix. Enter stages this edit without sending. Use /moa --draft for two fresh reviews.");
            return;
        }
        if (selection.Message.Attachments is { Count: > 0 } files)
        {
            string action = files.Count == 1 ? "attachment stays" : "attachments stay";
            diagnostics.WriteLine($"{files.Count} earlier {action} in the original chat. Leave the edit to use /attach PATH.");
        }
        if (AttachedContext.IsExpanded(selection.Message.Content))
            diagnostics.WriteLine("The saved workspace snapshot stays in the original chat. Review any current references before sending.");
        if (StagedItems(chat) is { } staged) diagnostics.WriteLine(staged);
        if (_editor != null)
            diagnostics.WriteLine("Edit the prompt and press Enter to send. Esc or an empty edit cancels. Slash text is literal.");
    }

    private async Task<(PromptSelection Selection, bool Fork)?> PickPromptAsync(string id, CancellationToken token)
    {
        var pages = new Stack<long>();
        long before = 0;
        while (true)
        {
            var page = _host.Store.PromptHistory(id, before, 10, token);
            if (page.Prompts.Count == 0) throw new InvalidOperationException("There are no earlier prompts to edit.");
            diagnostics.WriteLine($"Earlier prompts   {page.Total} total   •   newest first");
            foreach (var prompt in page.Prompts)
            {
                string files = prompt.HasAttachments ? " [attachments]" : "";
                diagnostics.WriteLine($"{prompt.Number,5}  {prompt.Timestamp.LocalDateTime:yyyy-MM-dd HH:mm}{files}  {PreviewLine(prompt.Snippet)}");
            }
            diagnostics.WriteLine("Enter N to edit or fork N to branch now. Use older or newer for pages. Type q to cancel.");
            diagnostics.Flush();
            DiscardTerminalInput(token);
            string? reply;
            if (_editor == null)
            {
                diagnostics.Write("pick › ");
                diagnostics.Flush();
                reply = await ReadLineAsync(token);
            }
            else reply = await _editor.ReadAsync(token, "pick");
            switch (reply?.Trim().ToLowerInvariant())
            {
                case null or "" or "q" or "cancel":
                    return null;
                case "older" or "n":
                    if (page.HasOlder)
                    {
                        pages.Push(before);
                        before = page.Prompts[^1].Sequence;
                    }
                    else diagnostics.WriteLine("Already at the oldest prompts.");
                    continue;
                case "newer" or "p":
                    if (!pages.TryPop(out before)) diagnostics.WriteLine("Already at the newest prompts.");
                    continue;
            }

            RewindCommand choice;
            try { choice = RewindCommand.Parse("/rewind", reply); }
            catch (ArgumentException)
            {
                diagnostics.WriteLine("Choose N or fork N using a displayed prompt number.");
                continue;
            }
            var selected = page.Prompts.FirstOrDefault(row => row.Number == choice.Number);
            if (selected == null)
            {
                diagnostics.WriteLine("Choose a prompt number from the displayed page.");
                continue;
            }
            return (_host.Store.SelectPrompt(id, selected, token), choice.Fork);
        }
    }

    private ReviewedWorkspaceInput? OpenRewindBranch(Conversation chat, PromptSelection selection,
        ReviewedWorkspaceInput? review = null)
    {
        if (chat.Session?.Id != selection.SessionId)
            throw new InvalidOperationException("The selected conversation changed. Choose a prompt again.");
        var child = _host.BranchForRewind(selection, review: review);
        chat.SwitchTo(child.Session, inheritStyle: true);
        string unit = selection.TurnsUndone == 1 ? "turn" : "turns";
        diagnostics.WriteLine($"Opened branch {child.Session.Id} before prompt {selection.Number} ({selection.TurnsUndone} {unit} back).");
        diagnostics.WriteLine($"Original chat {selection.SessionId} is unchanged. Resume it for /checkpoints or /rollback.");
        return child.Input;
    }

    private async Task SubmitEditAsync(Conversation chat, string text, CancellationToken token)
    {
        try
        {
            if (chat.Rewind is { Mixture: true } mixture)
            {
                StageMixtureEdit(chat, mixture, text);
                return;
            }
            GuardUnreviewedReplay(text);
            if (_host.Pause.IsPaused)
            {
                HoldInput(chat, text, text, null, chat.Rewind);
                return;
            }
            if (StagedItems(chat) is { } staged && !await ApproveTerminalSelectionAsync(
                new ApprovalRequest("rewind", "Include the currently staged items with this edit?", staged), token))
            {
                diagnostics.WriteLine("Not sent. Your edit and staged items are still available.");
                return;
            }
            await SubmitConversationAsync(chat, text, token, typedLine: text);
        }
        finally
        {
            // A declined reference or stale target must never turn an intended edit into a new message on the source.
            if (chat.Rewind is { } pending && !token.IsCancellationRequested)
                chat.Rewind = pending with { Text = EditableText(text) };
        }
    }

    private static string? StagedItems(Conversation chat)
    {
        if (chat.Files.Count == 0 && string.IsNullOrEmpty(chat.Skill)) return null;
        var items = chat.Files.Select(file => PreviewLine(file.Name)).ToList();
        if (!string.IsNullOrEmpty(chat.Skill)) items.Add("staged skill instructions");
        return "Pending for your next message   " + string.Join(", ", items);
    }

    private string EditableText(string text)
    {
        if (text.Length <= 16_384)
        {
            string draft = text.Replace("\r\n", "\n");
            if (!draft.Any(UnsafePreviewCharacter) && SecretRedactor.Redact(draft) == draft)
                return draft;
        }
        diagnostics.WriteLine("The prompt is lengthy or may contain sensitive or hidden text. Type a replacement.");
        return "";
    }

    private static string PreviewLine(string text)
    {
        string safe = SecretRedactor.Redact(AttachedContext.Original(text));
        string single = string.Concat(safe.Select(c => UnsafePreviewCharacter(c) || char.IsWhiteSpace(c) ? ' ' : c)).Trim();
        if (single.Length <= 140) return single;
        return single[..(char.IsHighSurrogate(single[139]) ? 139 : 140)] + "…";
    }

    private void ShowPlainEdit(RewindEdit edit)
    {
        if (edit.Text.Length > 0)
            diagnostics.WriteLine("Unsent draft\n  │ " + edit.Text.Replace("\n", "\n  │ "));
        diagnostics.WriteLine(edit.Mixture
            ? "Type /moa -- TEXT to stage a replacement. Enter an empty line to cancel."
            : "Type a replacement to send. Enter an empty line to cancel. A slash command leaves the edit.");
    }
}
