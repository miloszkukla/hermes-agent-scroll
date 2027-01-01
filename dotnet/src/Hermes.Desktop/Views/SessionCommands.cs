using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static bool SessionCommand(ReadOnlySpan<char> line) =>
        Matches(line, "/new") || Matches(line, "/reset") || Matches(line, "/branch") || Matches(line, "/fork") ||
        Matches(line, "/title") || Matches(line, "/rename") || Matches(line, "/resume") || Matches(line, "/continue");

    private async Task SessionCommandAsync(ChatViewModel chat, string command, string? draft)
    {
        if (_current != chat || _closing || _checkingClose || chat.Submitting) return;
        var fields = command.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string verb = fields[0].ToLowerInvariant();
        string? value = fields.Length > 1 ? fields[1] : null;
        if (chat.DraftConflict || chat.SavingInput is { IsCompleted: false } || chat.Removed)
        {
            chat.Warning = "Review the draft or finish the pending queue change before switching chats.";
            return;
        }
        bool newChat = verb is "/new" or "/reset";
        bool resume = verb is "/resume" or "/continue";
        if (!newChat && !resume && (chat.Busy || chat.IsGroup || chat.RunsLocalModel || chat.Archived || chat.ApiManaged))
        {
            chat.Warning = "Choose an idle direct chat to rename or branch.";
            return;
        }
        var host = _host;
        var gateway = _gateway;
        var token = _lifetime.Token;
        chat.Warning = null;
        chat.Submitting = true;
        try
        {
            if (draft == null) await SaveDraftAsync(chat);
            if (!Current()) return;
            if (resume)
            {
                if (!await ResumeChatAsync(value ?? (verb == "/continue" ? "latest" : ""), Current, token)) return;
            }
            else if (newChat)
            {
                if (value == null) await FreshAsync();
                else
                {
                    string title = SessionTitles.Validate(value);
                    if (gateway != null)
                    {
                        bool exclusive = gateway.SupportsExclusiveCreate;
                        if (!exclusive && !await ConfirmAsync("Open or create a chat",
                            $"This gateway may open an existing conversation named “{title}”. Check the history before sending a message. Nothing will be sent now.",
                            "Open or create")) return;
                        if (!Current()) return;
                        var mounted = await MountChatAsync(gateway, "", Current, open: install => exclusive
                            ? gateway.CreateNamedAsync(title, token, install)
                            : gateway.OpenNamedAsync(title, true, token, install, 100));
                        if (mounted == null || !Current()) return;
                        Select(mounted);
                        if (!exclusive) mounted.Warning = "The gateway may have opened an existing chat. Review this conversation before sending.";
                        await RefreshAsync();
                    }
                    else
                    {
                        var created = host.Sessions.NewInteractive(title, chat.RunsLocalModel ? host.Settings.Workspace : chat.Workspace,
                            chat.RunsLocalModel || chat.NeedsProviderReview ? null : chat.Model);
                        await OpenAsync(created.Id);
                    }
                }
            }
            else if (verb is "/branch" or "/fork")
            {
                if (chat.Id == null) throw new InvalidOperationException("Send a message before branching this chat.");
                await BranchByIdAsync(chat.Id, title: SessionTitles.BranchTitle(value));
            }
            else
            {
                if (chat.Id == null) throw new InvalidOperationException("Use /new NAME to start a named chat or send a message first.");
                await RenameAsync(chat.Id, value);
            }
            if (draft != null && chat.Draft == draft) await RestoreCommandDraftAsync(chat, verb);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_host == host && _gateway == gateway && !_closing) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }

        bool Current() => !_closing && _current == chat && _host == host && _gateway == gateway &&
            (draft == null || chat.Draft == draft) && !chat.Removed && !chat.DraftConflict;
    }

    private async Task RestoreCommandDraftAsync(ChatViewModel chat, string verb)
    {
        var previous = chat.SavedText ?? "";
        // Autosave can run between "/ne" and "/new". Keep unrelated drafts on the source tab.
        if (previous.StartsWith('/') && verb.StartsWith(previous, StringComparison.OrdinalIgnoreCase))
        {
            chat.Draft = "";
            await SaveDraftAsync(chat);
        }
        else chat.Draft = previous;
    }
}
