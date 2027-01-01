using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string LiveInputHint =
        "Use /live in the original private chat. Paste invitations only into Watch a reply. Nothing was sent.";
    private LiveView? _live;

    private bool LiveBlocksCommands(ChatViewModel chat)
    {
        if (chat != _live?.Chat || _live.Share != null && _live.Sending) return false;
        chat.Warning = "Disconnect live viewing before using other commands. Nothing was sent.";
        return true;
    }

    private sealed class LiveView(AgentHost host, ChatViewModel chat, string id, LiveReplyShare? share)
    {
        public AgentHost Host { get; } = host;
        public ChatViewModel Chat { get; } = chat;
        public string Id { get; } = id;
        public LiveReplyShare? Share { get; } = share;
        public CancellationTokenSource Stop { get; } = new();
        public bool Sending { get; set; }
        public LiveReplyFrame? Latest;
        public int Posted;
    }

    internal static bool LiveCommand(string draft) => Matches(draft.AsSpan().TrimStart(), "/live");

    internal void EndLiveView(ChatViewModel? chat = null)
    {
        if (_live is not { } view || chat != null && view.Chat != chat) return;
        _live = null;
        view.Chat.LiveStatus = null;
        view.Chat.LiveText = null;
        view.Share?.Dispose();
        view.Stop.Cancel();
        view.Stop.Dispose();
    }

    private void RefreshLiveView()
    {
        if (_live is not { } view) return;
        var chat = view.Chat;
        if (_closing || view.Host != _host || _gateway != null || chat != _current || chat.Id != view.Id ||
            chat.Remote || chat.Archived || chat.ApiManaged || chat.Removed || chat.RunsLocalModel ||
            chat.ReadingHistory || chat.IsGroup)
        {
            EndLiveView();
            return;
        }
        if (view.Share is { } share)
        {
            if (share.Closed || chat.WorkingElsewhere && !view.Sending ||
                !view.Sending && (chat.Busy || _host.Pause.IsPaused || !share.Connected && DateTimeOffset.UtcNow >= share.ExpiresAt))
            {
                EndLiveView();
                return;
            }
            chat.LiveStatus = view.Sending ? "Sharing this reply on this device" :
                share.Connected ? "Viewer connected · Share your next plain text reply" : "Waiting for a viewer on this device";
            return;
        }

        // This is a replacement preview only. Saved history, paging and usage remain authoritative.
        var frame = Volatile.Read(ref view.Latest);
        bool show = frame is { BaseSequence: > 0, Text.Length: > 0 } && chat.WorkingElsewhere &&
            chat.LastSequence == frame.BaseSequence && !chat.Busy;
        chat.LiveText = show ? frame!.Text : null;
        chat.LiveStatus = frame == null ? "Connecting to this chat’s owner…" :
            show ? "Live reply · Preview only" : "Viewer connected · Waiting for reply text";
    }

    private async Task WatchReplyAsync(LiveView view, string invitation)
    {
        var token = view.Stop.Token;
        try
        {
            void Receive(LiveReplyFrame frame)
            {
                if (token.IsCancellationRequested) return;
                Interlocked.Exchange(ref view.Latest, frame);
                if (Interlocked.Exchange(ref view.Posted, 1) != 0) return;
                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref view.Posted, 0);
                    if (_live == view) RefreshLiveView();
                });
            }

            await Task.Run(() => view.Host.ObserveLiveReplyAsync(view.Id, invitation, Receive, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_live == view)
                view.Chat.Warning = "Live view ended. Check that the invitation is current and both clients have the same private chat open.";
        }
        finally
        {
            if (_live == view)
            {
                EndLiveView();
                await ObservePanesAsync();
            }
        }
    }

    internal async Task LiveControlAsync(ChatViewModel chat, string? draft = null)
    {
        var fields = draft?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var command = fields.ElementAtOrDefault(1)?.ToLowerInvariant();
        if (fields.Length > 2 || command is not (null or "share" or "watch" or "status" or "stop"))
        {
            chat.Warning = "Use /live share, /live watch, /live status or /live stop. Keep the invitation out of chat.";
            return;
        }

        if (command == "stop")
        {
            EndLiveView(chat);
            if (draft != null && chat.Draft == draft) await RestoreCommandDraftAsync(chat, draft.TrimStart());
            return;
        }
        if (chat.HasBrowser)
        {
            chat.Warning = ReaderOnly;
            return;
        }
        if (chat != _current || _gateway != null || chat.Id is not { } id || !chat.HasComposer || chat.IsGroup ||
            chat.Remote || chat.RunsLocalModel || chat.DraftConflict || chat.Submitting || chat.ReadingHistory ||
            _closing || _checkingClose)
        {
            chat.Warning = LiveInputHint;
            return;
        }

        var host = _host;
        string original = chat.Draft;
        var files = chat.Files.ToArray();
        var token = _lifetime.Token;
        bool Current() => _current == chat && _host == host && _gateway == null && chat.Id == id && chat.HasComposer &&
            !chat.ReadingHistory && !chat.DraftConflict && !chat.RunsLocalModel && !chat.IsGroup && !chat.Remote &&
            !_closing && !_checkingClose && !token.IsCancellationRequested && chat.Draft == original && chat.Files.SequenceEqual(files);

        RefreshLiveView();
        if (command == "status" || _live != null)
        {
            if (draft != null && chat.Draft == draft && Current()) await RestoreCommandDraftAsync(chat, draft.TrimStart());
            chat.ShowNotice(chat.LiveStatus ?? "No live view is active.");
            return;
        }
        if (chat.Busy)
        {
            chat.Warning = "Start live viewing before a new reply in this window.";
            return;
        }

        chat.Submitting = true;
        try
        {
            chat.Warning = null;
            if (command == null)
            {
                var menu = new Sheet("Live reply viewing", null, 550, 345);
                menu.Form.Children.Add(Ui.Label("Use two local clients with the same profile and private chat. The original client keeps control.", "muted"));
                menu.Form.Children.Add(Ui.Button("Share my next reply", (_, _) => { command = "share"; menu.Close(true); }));
                menu.Form.Children.Add(Ui.Button("Watch a reply", (_, _) => { command = "watch"; menu.Close(true); }, "outline"));
                if (!await menu.OpenAsync(this, menu.Cancel, token) || !Current()) return;
            }

            if (command == "share")
            {
                if (chat.Reasoning != null)
                {
                    chat.Warning = "Use /reasoning reset before sharing a reply.";
                    return;
                }
                if (chat.Fast != null)
                {
                    chat.Warning = "Use /fast off before sharing a reply.";
                    return;
                }
                if (!chat.CanPost || chat.WorkingElsewhere || files.Length > 0 || chat.LocalQueue.Count != 0 ||
                    chat.HasGoal || chat.HasLoop || chat.NeedsProviderReview || _host.Pause.IsPaused)
                {
                    chat.Warning = "Use an idle private chat with an approved model, no files, no automation and an empty queue.";
                    return;
                }
                var review = new Sheet("Share the next reply?", "Create invitation", 595, 455);
                review.Form.Children.Add(Ui.Label(chat.Title, "section"));
                review.Form.Children.Add(Ui.Label($"Profile   {host.Profile.Name}\nChat   {id}\nModel   {chat.Model}"));
                review.Form.Children.Add(Ui.Label("A single viewer in this chat on this device can see partial assistant text. A reply can quote sensitive data. It may change before it is saved.", "muted"));
                review.Form.Children.Add(Ui.Label("Tools and permissions stay here. Only your next plain text message is eligible. Changing chats or disconnecting ends the preview.", "muted"));
                if (!await review.OpenAsync(this, review.Cancel, token) || !Current() || chat.Busy || !chat.CanPost) return;

                var share = host.ArmLiveReply(id);
                bool keep = false;
                try
                {
                    var sheet = new Sheet("Local viewer invitation", "Done", 625, 425);
                    sheet.Cancel.Content = "Revoke";
                    var field = Ui.Input(share.Invitation);
                    field.IsReadOnly = true;
                    AutomationProperties.SetName(field, "Single-use invitation");
                    sheet.Form.Children.Add(Ui.Label("In the other client, open this same private chat and use /live watch. Enter the invitation in its password field.", "muted"));
                    sheet.Form.Children.Add(field);
                    sheet.Form.Children.Add(Ui.Label($"Connect by {share.ExpiresAt.ToLocalTime():HH:mm:ss}. A viewer can stay for up to 30 minutes. Treat the invitation as a password. Clipboard history may keep a copy.", "muted"));
                    sheet.Actions.Children.Insert(0, Ui.Button("Copy invitation", (s, _) =>
                        Run(() => Ui.CopyAsync((Button)s!, share.Invitation)), "outline"));
                    try
                    {
                        if (!await sheet.OpenAsync(this, sheet.Cancel, token) || !Current() || chat.Busy || !chat.CanPost ||
                            share.Closed || !share.Connected && DateTimeOffset.UtcNow >= share.ExpiresAt) return;
                    }
                    finally { field.Text = ""; }
                    _live = new(host, chat, id, share);
                    keep = true;
                }
                finally { if (!keep) share.Dispose(); }
            }
            else if (command == "watch")
            {
                var watch = new Sheet("Watch a reply", "Connect", 570, 370);
                watch.Form.Children.Add(Ui.Label(chat.Title, "section"));
                watch.Form.Children.Add(Ui.Label("Use the invitation shown in this chat’s original window. Live text is temporary. Only the original client can answer prompts or stop generation.", "muted"));
                var field = Ui.Input(null, "Single-use invitation");
                field.PasswordChar = '●';
                field.MaxLength = 128;
                field.IsUndoEnabled = false;
                AutomationProperties.SetName(field, "Single-use invitation");
                watch.Form.Children.Add(field);
                string invitation;
                try
                {
                    if (!await watch.OpenAsync(this, field, token) || !Current() || chat.Busy) return;
                    invitation = field.Text?.Trim() ?? "";
                }
                finally { field.Text = ""; }
                if (!LiveReplyShare.ValidInvitation(invitation))
                {
                    chat.Warning = "Enter the complete single-use invitation shown by the other client.";
                    return;
                }
                var view = _live = new(host, chat, id, null);
                Run(() => WatchReplyAsync(view, invitation));
            }
            if (draft != null && chat.Draft == draft && Current()) await RestoreCommandDraftAsync(chat, draft.TrimStart());
            RefreshLiveView();
        }
        finally { chat.Submitting = false; }
    }
}
