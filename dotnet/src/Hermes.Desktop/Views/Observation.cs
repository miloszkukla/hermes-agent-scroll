using Avalonia.Threading;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _observationTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _observing;
    private (long, long)? _sidebarMarker;

    private static void ShowOwnership(ChatViewModel chat, bool occupied)
    {
        if (chat.Codex is { IsRunning: true } owner && owner.SessionId == chat.Id) occupied = false;
        chat.WorkingElsewhere = occupied;
        chat.CanPost = !occupied && !chat.Removed && !chat.Archived && !chat.ApiManaged;
    }

    /// <summary>Observe only visible local chats. The client owning a turn handles approvals and partial text.</summary>
    internal async Task ObservePanesAsync()
    {
        if (_observing || _closing || _checkingClose || !_ready || _gateway != null || !IsVisible) return;
        _observing = true;
        var host = _host;
        try
        {
            var focused = _current;
            var activeId = focused.Id;
            var (paused, marker, unread) = await Task.Run(() => (host.Pause.IsPaused, host.Store.ChangeMarker(),
                activeId == null ? null : host.Store.UnreadCompletion(activeId)), _lifetime.Token);
            if (_closing || _checkingClose || host != _host || _gateway != null) return;
            ShowDispatchState(paused);
            RefreshLiveView();
            bool refresh = _sidebarMarker != marker;
            _sidebarMarker = marker;
            if (unread is { } sequence && focused == _current && activeId != null && focused.Id == activeId &&
                IsVisible && IsActive && WindowState != Avalonia.Controls.WindowState.Minimized &&
                _questions.CurrentCount != 0 && !OwnedWindows.Any(w => w.IsVisible) && Chat.ShowsReply(focused, sequence))
                refresh |= await Task.Run(() => host.Store.MarkCompletionRead(activeId, sequence), _lifetime.Token);
            foreach (var chat in new[] { _current, OtherPane?.DataContext as ChatViewModel })
            {
                if (chat?.Id is not { } id || chat.Remote || chat.Removed || chat.Busy || chat.Submitting) continue;
                if (_closing || host != _host || _gateway != null) return;
                var cursor = chat.LastSequence;
                var cached = chat.StoreMarker;
                var codex = chat.Codex;
                bool occupied = chat.WorkingElsewhere;
                var result = await Task.Run(() => Changes(host, id, cursor, cached, occupied, codex != null), _lifetime.Token);
                if (_closing || _checkingClose || host != _host || _gateway != null || chat.Id != id ||
                    chat.Codex != codex || chat.Busy || chat.Submitting || chat.LastSequence != cursor || ViewFor(chat) == null) continue;
                refresh |= chat.WorkingElsewhere != result.Occupied;
                ShowOwnership(chat, result.Occupied);
                if (cached == result.Marker && occupied == result.Occupied) continue;
                chat.StoreMarker = result.Marker;
                if (result.Snapshot is not { } view)
                {
                    if (codex != null) await ReleaseCodexAsync(codex, true);
                    MarkRemoved(chat);
                    refresh = true;
                    continue;
                }

                var session = view.Session;
                if (codex != null && (session.Archived || session.ApiManaged || session.Workspace != null || session.Model != codex.Model))
                {
                    await ReleaseCodexAsync(codex, true);
                    chat.StoreMarker = null;
                    chat.CanPost = false;
                    continue;
                }
                bool renamed = chat.Title != session.Title;
                refresh |= renamed || chat.Archived != session.Archived || view.Messages.Count > 0;
                chat.Title = session.Title;
                chat.Archived = session.Archived;
                chat.Workspace = session.Workspace;
                chat.Model = session.Model ?? host.Settings.Model;
                chat.NeedsProviderReview = !chat.RunsLocalModel && result.Review;
                chat.Goal = result.Goal;
                chat.Loop = result.Loop;
                chat.UpdateUsage(session.InputTokens, session.OutputTokens);
                chat.LocalQueue = result.Queue;
                UpdateLocalQueueLabel(chat);
                ShowOwnership(chat, result.Occupied);
                chat.AppendWindow(view);
                RefreshLiveView();
                chat.Activity = "";
                if (view.Messages.Count > 0 || view.Reset)
                {
                    MarkUpdated(chat);
                    ViewFor(chat)?.Follow();
                }
                if (renamed)
                {
                    if (_current == chat) RefreshHeader();
                    else RecordTab(chat);
                }
                if (view.Messages.Count > 0 || view.Reset) await LoadRepliesAsync(chat);
            }
            if (refresh && !_closing && host == _host && _gateway == null) await RefreshAsync();
            foreach (var pane in new[] { PrimaryPane, _rightPane })
                if (pane != null && !_closing && host == _host && _gateway == null)
                    await pane.ObserveReactionsAsync(host.Store, marker, _lifetime.Token);
        }
        catch (ObjectDisposedException) when (_closing || host != _host) { }
        finally { _observing = false; }
    }

    private sealed record Observation((long, long) Marker, bool Occupied, TranscriptPage? Snapshot = null,
        bool Review = false, IReadOnlyList<QueuedInput>? Inputs = null, SessionGoal? Goal = null, SessionLoop? Loop = null)
    {
        public IReadOnlyList<QueuedInput> Queue => Inputs ?? [];
    }

    private static Observation Changes(AgentHost host, string id, long cursor, (long, long)? cached, bool wasOccupied, bool ownsCodex)
    {
        var marker = host.Store.ChangeMarker();
        bool occupied = !ownsCodex && host.ChatInUse(id);
        if (cached == marker && occupied == wasOccupied) return new(marker, occupied);
        try
        {
            var view = host.Store.HistoryPage(id, afterSequence: cursor);
            if (view is { HasNewer: true } && host.Store.HistoryPage(id) is { } latest)
                view = latest with { Reset = true };
            if (view == null || view.Session.ApiManaged) return new(marker, occupied, view);
            return new(marker, occupied, view, host.ReviewProvider(id).NeedsConfirmation, host.Store.QueuedInputs(id),
                host.CurrentGoal(id), host.CurrentLoop(id));
        }
        catch (KeyNotFoundException) when (host.Store.Get(id) == null)
        {
            return new(marker, false);
        }
    }

    private const string RecoverMissingDraft = "This chat was deleted in another client. Recover the draft or discard it before leaving.";

    private static void MarkRemoved(ChatViewModel chat)
    {
        chat.Removed = true;
        chat.ReplyTarget = null;
        chat.Goal = null;
        chat.Loop = null;
        chat.Archived = false;
        ShowOwnership(chat, false);
        chat.LocalQueue = [];
        chat.QueueLabel = null;
        chat.DraftConflict = !chat.ApiManaged && (chat.Files.Count > 0 || chat.Draft.Length > 0);
        chat.Warning = chat.DraftConflict ? RecoverMissingDraft : "This chat was deleted in another client.";
    }
}
