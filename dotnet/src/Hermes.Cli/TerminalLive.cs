using Hermes.Application;
using Hermes.Context;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string LiveRefusal =
        "Type /live share, watch, status or stop in a private local chat with an attended terminal editor.";
    internal const string InvitationRefusal =
        "Live invitation ignored. Type /live watch first, then use its masked field.";

    // Hide even a partial paste as soon as its public prefix is present.
    internal static bool HasLiveInvitation(string? text) =>
        text?.Contains(LiveReplyShare.InvitationPrefix, StringComparison.OrdinalIgnoreCase) == true;

    internal static void GuardLiveControl(string line)
    {
        var reason = ControlReason(line, null);
        if (reason is LiveRefusal or InvitationRefusal) throw new ArgumentException(reason);
    }

    private bool LiveControl(Conversation chat, string action)
    {
        if (action == "stop")
        {
            bool sharing = chat.Live is { Closed: false };
            chat.StopLive();
            diagnostics.WriteLine(sharing ? "Sharing stopped. Any running turn continues." : "No live share in this terminal.");
            return true;
        }
        if (action != "status") return false;
        if (chat.Live is not { Closed: false } share)
        {
            chat.StopLive();
            diagnostics.WriteLine("No live share in this terminal.");
        }
        else diagnostics.WriteLine(share.Connected ? "One read-only viewer connected." :
            $"One reply armed. Viewer must join by {share.ExpiresAt.LocalDateTime:T}. Use /live stop to revoke.");
        return true;
    }

    private SessionInfo LiveChat(Conversation chat, bool sharing)
    {
        if (chat.Session == null || _host.Store.Get(chat.Session.Id) is not { Archived: false, ApiManaged: false } current)
            throw new InvalidOperationException("Select an existing, unarchived private chat first.");
        if (!sharing) return current;
        _host.Pause.EnsureRunning();
        if (_host.ChatInUse(current.Id) || chat.Permit != null || _host.Store.QueuedInputs(current.Id).Count != 0 ||
            _host.CurrentGoal(current.Id) != null || _host.CurrentLoop(current.Id) != null)
            throw new InvalidOperationException("Share from an idle chat without a queue, goal or loop.");
        if (chat.Files.Count != 0 || !string.IsNullOrEmpty(chat.Skill) || chat.Held != null || chat.Rewind != null ||
            chat.ReferenceDraft != null || chat.Mixture != null || chat.Parked.ContainsKey(current.Id) ||
            current.Draft.Length != 0 || SavedInputs.Local(_host.Profile).Any(draft => draft.Id == current.Id))
            throw new InvalidOperationException("Finish pending drafts, attachments and staged skills before sharing.");
        if (chat.Model != null && chat.Model != (current.Model ?? _host.Settings.Model))
            throw new InvalidOperationException("Share with the selected chat's own model.");
        return current;
    }

    private async Task LiveCommandAsync(Conversation chat, string line, string action, CancellationToken token)
    {
        if (!PrivateWriteTerminal || _editor is not { } editor || !ReferenceEquals(output, Console.Out) ||
            _args.Json || _args.StreamJson || line.Any(char.IsControl))
            throw new InvalidOperationException(LiveRefusal);
        if (LiveControl(chat, action)) return;
        if (action is not ("share" or "watch")) throw new ArgumentException(LiveRefusal);
        if (action == "share" && chat.Fast != null)
            throw new InvalidOperationException("Use /fast normal before sharing a reply.");
        if (chat.Reasoning != null)
            throw new InvalidOperationException("Use /reasoning reset before sharing a reply.");
        if (chat.Live is { Closed: false })
            throw new InvalidOperationException("Use /live stop before sharing or watching another reply.");
        chat.StopLive();
        var current = LiveChat(chat, sharing: action == "share");
        var screen = new TerminalLiveScreen(editor, diagnostics);
        string scope = TerminalText.Visible($"{_host.Profile.Name} • {current.Id}", TerminalSecrets(), 150);
        if (action == "watch")
        {
            string[] secrets = TerminalSecrets();
            await screen.WatchAsync(scope, (invitation, receive, ct) =>
                _host.ObserveLiveReplyAsync(current.Id, invitation, receive, ct), secrets, token);
            diagnostics.WriteLine("Left live view. No message sent. Use /history for saved replies.");
            return;
        }

        diagnostics.WriteLine($"Share one reply • {scope}");
        diagnostics.WriteLine("One viewer in this local profile and chat can see the next direct assistant preview.");
        diagnostics.WriteLine("The reply can repeat private context. Only reveal the invitation on a trusted, unrecorded screen.");
        DiscardTerminalInput(token);
        if (!await ConfirmOnceAsync("Show a single-use invitation and arm the next typed message?", token))
        {
            diagnostics.WriteLine("Sharing declined.");
            return;
        }
        token.ThrowIfCancellationRequested();
        if (LiveChat(chat, sharing: true) != current)
            throw new InvalidOperationException("The selected conversation changed. Start a fresh share.");
        var share = _host.ArmLiveReply(current.Id);
        bool armed = false;
        try
        {
            if (!await screen.InviteAsync(scope, share, token))
            {
                diagnostics.WriteLine("Invitation closed. Nothing shared.");
                return;
            }
            chat.WhenArmed = current;
            chat.Live = share;
            armed = true;
            diagnostics.WriteLine("One reply armed. Type a fresh text message. /live status checks the viewer. /live stop revokes.");
        }
        finally { if (!armed) share.Dispose(); }
    }

    private async Task<int> SubmitSharedTurnAsync(Conversation chat, string question, CancellationToken token)
    {
        try
        {
            try
            {
                if (!PrivateWriteTerminal || question.TrimStart().StartsWith('/') || WorkspaceReferences.HasReferences(question) ||
                    AttachedContext.IsExpanded(question))
                    throw new InvalidOperationException("Sharing requires fresh, directly typed text without workspace references.");
                if (chat.Live is not { Closed: false } share || !share.Connected && DateTimeOffset.UtcNow >= share.ExpiresAt ||
                    share.SessionId != chat.Session?.Id || LiveChat(chat, sharing: true) != chat.WhenArmed)
                    throw new InvalidOperationException("The invitation or chat changed.");
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                _editor!.SaveDraft(question);
                diagnostics.WriteLine("Sharing stopped. Nothing sent. Review this draft before sending privately.");
                throw;
            }
            return await SubmitConversationAsync(chat, question, token, typedLine: question, liveReply: chat.Live);
        }
        finally { chat.StopLive(); }
    }
}
