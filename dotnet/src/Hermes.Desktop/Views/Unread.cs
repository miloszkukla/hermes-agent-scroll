using Avalonia;
using Avalonia.Controls;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView
{
    // Being in the live collection does not imply the reply reached the screen.
    // Older pages, an outstanding scroll and a truncated preview all defer reading.
    internal bool ShowsReply(ChatViewModel chat, long sequence)
    {
        AttachTranscriptScroll();
        if (_chat != chat || chat.Remote || chat.IsGroup || chat.ApiManaged || chat.Removed || chat.Busy ||
            chat.Submitting || chat.ReadingHistory || chat.LoadingHistory || !chat.Following || _moving || _jumpPending ||
            !Transcript.IsEffectivelyVisible || _scroll == null || _scroll.Viewport.Height <= 0 ||
            _scroll.Extent.Height - _scroll.Viewport.Height - _scroll.Offset.Y > 1) return false;

        foreach (var container in Transcript.GetRealizedContainers())
        {
            if (container.DataContext is not ChatItem { IsAssistant: true, IsStreaming: false, Preview: false } row ||
                row.Source.Sequence != sequence || !container.IsEffectivelyVisible) continue;
            return container.TranslatePoint(default, _scroll) is { } point &&
                point.Y < _scroll.Bounds.Height && point.Y + container.Bounds.Height > 0;
        }
        return false;
    }
}

public sealed partial class MainWindow
{
    internal void AddReadActions(List<(string, Action)> actions, Control control, string id)
    {
        var host = _host;
        long? pending = control.DataContext is ChatRow row ? row.UnreadSequence : host.Store.UnreadCompletion(id);
        if (pending is long sequence)
            actions.Add(("Mark read", () => Run(async () =>
            {
                if (_closing || _gateway != null || _host != host) return;
                await Task.Run(() => host.Store.MarkCompletionRead(id, sequence), _lifetime.Token);
                if (!_closing && _gateway == null && _host == host) await RefreshAsync();
            })));
        actions.Add(("Mark all private chats read…", () => Run(MarkAllPrivateReadAsync)));
    }

    internal async Task MarkAllPrivateReadAsync()
    {
        if (_gateway != null) throw new InvalidOperationException("Switch to a local profile to mark private replies read.");
        var host = _host;
        var review = await Task.Run(host.Store.ReviewUnread, _lifetime.Token);
        if (_closing || _gateway != null || host != _host) return;
        if (review.Count == 0)
        {
            await ShowTextAsync("Private replies", $"All private chats in {host.Profile.Name} are already read.");
            return;
        }
        var count = review.Count == 1 ? "1 private chat" : $"{review.Count} private chats";
        if (!await ConfirmAsync("Mark all private chats read?",
            $"Mark {count} in {host.Profile.Name} as read? This covers all unarchived private chats across all filters. " +
            "Replies that arrive after this review stay unread.", "Mark all read")) return;
        if (_closing || _gateway != null || host != _host) return;
        await Task.Run(() => host.Store.MarkAllRead(review), _lifetime.Token);
        if (!_closing && _gateway == null && host == _host) await RefreshAsync();
    }
}
