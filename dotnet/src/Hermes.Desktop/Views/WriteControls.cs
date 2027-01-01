using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static bool WriteControl(ReadOnlySpan<char> line)
    {
        if (!Matches(line, "/memory") && !Matches(line, "/skills")) return false;
        var rest = line[7..].TrimStart();
        return Matches(rest, "pending") || Matches(rest, "mode") || Matches(rest, "approval") ||
            Matches(rest, "diff") || Matches(rest, "approve") || Matches(rest, "apply") ||
            Matches(rest, "reject") || Matches(rest, "deny") || Matches(rest, "drop");
    }

    private void CheckQueuedOperator(string text)
    {
        if (IsSavedGoalControl(text))
            throw new InvalidOperationException(GoalContractHint);
        if (FileRecoveryCommand.Matches(text))
            throw new InvalidOperationException(FileRecoveryCommand.Hint);
        if (Matches(text.AsSpan().TrimStart(), "/browser"))
            throw new InvalidOperationException(BrowserHint);
        if (ModelControl(text.AsSpan().TrimStart()))
            throw new InvalidOperationException(ModelControlHint);
        if (Matches(text.AsSpan().TrimStart(), "/busy"))
            throw new InvalidOperationException(BusyInputSettings.PrivateOnly);
        if (Matches(text.AsSpan().TrimStart(), "/fast"))
            throw new InvalidOperationException(FastHint);
        if (ClipboardCommand(text.AsSpan().TrimStart()))
            throw new InvalidOperationException(ClipboardHint);
        if (ProfileControl(text.AsSpan().TrimStart()))
            throw new InvalidOperationException(ProfileControlHint);
        if (ImageCommand.Matches(text))
            throw new InvalidOperationException(ImageCommand.Hint);
        if (ToolControlCommand.Matches(text))
            throw new InvalidOperationException(ToolControlCommand.Hint);
        if (LiveCommand(text) || LiveReplyShare.ContainsInvitation(text))
            throw new InvalidOperationException(LiveInputHint);
        if (TransferControl(text.AsSpan().TrimStart()))
            throw new InvalidOperationException(TransferHint);
        if (Matches(text.AsSpan().TrimStart(), "/discard"))
            throw new InvalidOperationException(DiscardQueueWarning);
        if (NavigationCommand(text.AsSpan().TrimStart()))
            throw new InvalidOperationException(NavigationHint);
        if (Matches(text.AsSpan().TrimStart(), "/autoprune"))
            throw new InvalidOperationException(RetentionQueueWarning);
        if (Matches(text.AsSpan().TrimStart(), "/moa"))
            throw new InvalidOperationException(MixtureQueueWarning);
        if (Matches(text.AsSpan().TrimStart(), "/worktree"))
            throw new InvalidOperationException(WorktreeQueueWarning);
        if (Matches(text.AsSpan().TrimStart(), "/curator"))
            throw new InvalidOperationException(CuratorQueueWarning);
        if (BundleControl(text.AsSpan().TrimStart()) || IsBundleShortcut(text))
            throw new InvalidOperationException(BundleQueueWarning);
        if (TemplateControl(text.AsSpan().TrimStart()))
            throw new InvalidOperationException("Review automations directly in a private chat. Nothing was queued or sent.");
        if (WriteControl(text.AsSpan().TrimStart()))
            throw new InvalidOperationException("Review memory and skill proposals directly in a private chat. Nothing was queued or sent.");
    }

    private void AddWriteInbox(Sheet sheet, string area)
    {
        if (_current.ApiManaged || _current.RunsLocalModel || _current.Remote) return;
        var mode = _host.GetWriteMode(area);
        var count = _host.PendingWrites(area).Count;
        sheet.Form.Children.Add(Ui.Columns(Ui.Label(mode.Enabled ? "Agent edits wait for later review." :
            "Agent edits use live approval.", "muted"), Ui.Button($"Proposals ({count})", (_, _) =>
        {
            sheet.Close();
            Run(() => OpenWriteInboxAsync(area));
        }, "outline"), "*,Auto"));
    }

    private Task OpenWriteInboxAsync(string area) => WriteControlAsync(_current, null, area);

    private async Task WriteControlAsync(ChatViewModel chat, string? draft, string? area = null)
    {
        if (_current != chat || _closing || _checkingClose || chat.Submitting) return;
        if (_gateway != null || chat.Remote || chat.ApiManaged || chat.IsGroup || chat.RunsLocalModel || chat.Removed)
        {
            chat.Warning = "Review proposals in a private chat on this device.";
            return;
        }
        var host = _host;
        var token = _lifetime.Token;
        bool Current() => !_closing && _current == chat && !chat.Removed && _host == host && _gateway == null &&
            (draft == null || chat.Draft == draft);
        chat.Warning = null;
        chat.Submitting = true;
        try
        {
            WriteCommand command;
            if (area != null) command = new(area, WriteAction.Pending);
            else
            {
                var fields = draft!.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                command = WriteCommand.Parse(fields[0], fields[1]) ?? throw new ArgumentException("Choose /memory pending or /skills pending.");
            }
            if (command.Action == WriteAction.Pending || command is { Action: WriteAction.Mode, Enabled: null })
                await BrowseWritesAsync(host, command.Area, Current, token);
            else if (command.Action == WriteAction.Mode)
            {
                var mode = host.GetWriteMode(command.Area);
                if (mode.Enabled != command.Enabled && !await ConfirmWriteModeAsync(host, mode, Current, token)) return;
                if (Current()) chat.ShowNotice(ModeMessage(host.GetWriteMode(command.Area)));
            }
            else
            {
                string[] ids = command.Id == "all"
                    ? host.PendingWrites(command.Area).Where(item => item.Status == WriteStatus.Pending).Select(item => item.Id).ToArray()
                    : [command.Id!];
                if (ids.Length == 0) chat.Warning = "No pending proposals to decide.";
                for (int i = 0; i < ids.Length && Current(); i++)
                {
                    var review = await Task.Run(() => host.ReviewWrite(command.Area, ids[i]), token);
                    if (!Current()) return;
                    string? progress = ids.Length == 1 ? null : $"Proposal {i + 1} of {ids.Length}";
                    var result = await ShowWriteReviewAsync(host, review, command.Action, Current, token, progress);
                    if (!Current()) return;
                    if (result == null && command.Action != WriteAction.Diff) return;
                    if (result != null)
                    {
                        if (result is WriteStatus.Conflict or WriteStatus.Interrupted)
                        {
                            chat.Warning = DecisionMessage(result.Value);
                            break;
                        }
                        chat.ShowNotice(DecisionMessage(result.Value));
                    }
                }
            }
            if (draft != null && Current())
                await RestoreCommandDraftAsync(chat, draft.TrimStart());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_host == host && !_closing) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }
    }

    private static string ModeMessage(WriteMode mode) => mode.Enabled
        ? $"Deferred review is on for {mode.Area}. Agent edits will wait in this profile’s inbox."
        : $"Deferred review is off for {mode.Area}. New agent edits require live approval.";

    private static string DecisionMessage(WriteStatus status) => status switch
    {
        WriteStatus.Applied => "Applied the reviewed change. Future chats can use the updated library.",
        WriteStatus.Rejected => "Rejected the proposal. No files changed.",
        WriteStatus.Conflict => "The files changed or are unavailable. Nothing was applied. Request a fresh proposal.",
        WriteStatus.Dismissed => "Dismissed the interrupted record. No file changes were undone.",
        _ => "Publishing was interrupted. Check the files before dismissing this record. It will not run again."
    };
}
