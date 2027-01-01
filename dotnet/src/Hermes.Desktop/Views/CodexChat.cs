using System.Text;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private ICodexChat? _ownedCodex;
    private Task? _retiringCodex;
    private const string CodexInputHint = "Codex accepts direct text only. Keep files, commands and live input in a separate chat.";

    private async Task WatchCodexAsync(ICodexChat thread, CancellationToken token)
    {
        try { await thread.Completion.WaitAsync(token); }
        catch (Exception) { /* The process error may contain private account details. */ }
        if (!token.IsCancellationRequested) await ReleaseCodexAsync(thread, true);
    }

    internal async Task<bool> StopCodexAsync(ICodexChat thread)
    {
        if (thread != _ownedCodex || _retiringCodex != null) return false;
        if (!await ConfirmAsync("End this Codex chat?",
            "This stops any active reply. The thread cannot resume. Your transcript and draft stay on this device. Sending this history later requires a provider review.",
            "End chat") || thread != _ownedCodex) return false;
        if (_open.TryGetValue(thread.SessionId, out var chat)) await SaveDraftAsync(chat);
        await ReleaseCodexAsync(thread, false);
        return true;
    }

    private Task ReleaseCodexAsync(ICodexChat thread, bool unexpected)
    {
        if (thread != _ownedCodex) return Task.CompletedTask;
        return _retiringCodex ??= RetireAsync();

        async Task RetireAsync()
        {
            // Publish the retirement task before cancellation can wake a second watcher.
            await Task.Yield();
            if (_open.TryGetValue(thread.SessionId, out var active) && active.Codex == thread)
                active.Turn?.Cancel();
            try { await thread.DisposeAsync(); }
            catch (Exception) { unexpected = true; }
            finally
            {
                _ownedCodex = null;
                _retiringCodex = null;
                if (_open.TryGetValue(thread.SessionId, out var chat) && chat.Codex == thread)
                {
                    chat.Codex = null;
                    chat.NeedsProviderReview = true;
                    ShowOwnership(chat, false);
                    chat.Warning = unexpected
                        ? "Codex disconnected. Check the last message before sending again. Nothing was retried."
                        : "Codex ended. Review a provider before sending this saved history.";
                }
                if (!_closing) RefreshHeader();
            }
        }
    }

    // The local host owns the full Codex thread. Never go through ordinary provider selection,
    // draft expansion, queue draining, tool approval or fallback, even if the owner just ended.
    private async Task SendCodexTextAsync(ChatViewModel chat, ICodexChat thread)
    {
        if (chat.Busy || chat.Submitting || _closing || _checkingClose || _retiringCodex != null) return;
        var draft = chat.Draft;
        var text = draft.Trim();
        if (text.Length == 0) return;
        if (Matches(text, "/codex"))
        {
            await CodexCommandAsync(chat, text);
            return;
        }
        if (thread != _ownedCodex || chat.Id != thread.SessionId || chat.Model != thread.Model ||
            !thread.IsRunning || thread.Completion.IsCompleted)
        {
            await ReleaseCodexAsync(thread, true);
            return;
        }
        if (chat != _current || _gateway != null || chat.Remote || chat.ApiManaged || chat.IsGroup || chat.Workspace != null ||
            !chat.CanPost || !chat.HasComposer || chat.DraftConflict || chat.WorkingElsewhere || chat.HasReplyTarget ||
            chat.BrowsingInput || chat.BusyDraft || chat.LocalModel != null || chat.Fast != null || chat.Reasoning != null ||
            chat.HasBrowser || _live?.Chat == chat || chat.HasGoal || chat.HasLoop || chat.Files.Count != 0 ||
            chat.LocalQueue.Count != 0 || _host.Store.QueuedInputs(thread.SessionId).Count != 0 ||
            text.StartsWith('/') || LiveReplyShare.ContainsInvitation(text) ||
            WorkspaceReferences.HasReferences(text) || AttachedContext.IsExpanded(text))
        {
            chat.Warning = CodexInputHint;
            return;
        }
        if (Encoding.UTF8.GetByteCount(text) > 128 * 1024)
        {
            chat.Warning = "Shorten this message to 128 KiB of UTF-8 text or less.";
            return;
        }
        if (WorkspaceReferences.HasHiddenControls(text) || _host.RedactCredentials(text) != text)
        {
            chat.Warning = "Remove credentials and hidden control characters before sending this message.";
            return;
        }
        if (HoldNewWork(chat)) return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        chat.Turn = cts;
        chat.Busy = true;
        chat.Warning = null;
        try
        {
            await SendLocalTurnAsync(chat, new ChatMessage("user", text), draft, null, null, cts.Token, codex: thread);
        }
        catch (Exception) { await ReleaseCodexAsync(thread, !cts.IsCancellationRequested); }
        finally
        {
            chat.Turn = null;
            chat.Busy = false;
            chat.Activity = "";
            if (!_closing)
            {
                if (_current == chat) RefreshHeader();
                else MarkUpdated(chat);
                ViewFor(chat)?.Follow();
                await RefreshAsync();
            }
        }
    }
}
