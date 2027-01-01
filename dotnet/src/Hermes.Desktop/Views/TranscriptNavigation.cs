using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView
{
    private void ReadEarlier(object? sender, RoutedEventArgs e)
    {
        if (_chat != null) Owner.Run(() => Owner.ReadHistoryAsync(_chat));
    }

    private void ReadLater(object? sender, RoutedEventArgs e)
    {
        if (_chat != null) Owner.Run(() => Owner.ReadHistoryAsync(_chat, later: true));
    }

    private void ReadFull(object? sender, RoutedEventArgs e)
    {
        if (_chat != null && sender is Control { DataContext: ChatItem item })
            Owner.Run(() => Owner.LoadMessageAsync(_chat, item));
    }

    internal void ShowHistoryItem(ChatItem? item)
    {
        if (_chat == null) return;
        _chat.Following = false;
        Jump.IsVisible = !_chat.ReadingHistory;
        if (item == null) return;
        if (item.IsTool || item.HasWorkspaceContext || item.IsAutomaticPrompt) item.Expanded = true;
        Transcript.UpdateLayout();
        Transcript.ScrollIntoView(item);
    }

    internal async Task InsertHistoryAsync(ChatViewModel chat, Action insert)
    {
        Transcript.UpdateLayout();
        var anchor = Transcript.GetRealizedContainers().OfType<ListBoxItem>()
            .Select(c => (Row: c.DataContext as ChatItem, Top: c.TranslatePoint(default, this)?.Y, c.Bounds.Height))
            .Where(item => item.Row != null && item.Top + item.Height > (Transcript.TranslatePoint(default, this)?.Y ?? 0))
            .OrderBy(item => item.Top).FirstOrDefault();
        var previous = chat.Items.FirstOrDefault();
        bool reveal = chat.Following && anchor.Row != previous;
        var row = reveal ? previous : anchor.Row;
        double? desired = reveal ? Transcript.TranslatePoint(default, this)?.Y + Transcript.Bounds.Height * .6 : anchor.Top;
        chat.Following = false;
        _moving = true;
        try
        {
            insert();
            if (row == null || desired == null || _scroll == null) return;
            for (int pass = 0; pass < 3; pass++)
            {
                if (chat != _chat || chat.ReadingHistory || chat.Following || !chat.Items.Contains(row)) return;
                Transcript.UpdateLayout();
                if (Transcript.ContainerFromItem(row) == null)
                {
                    Transcript.ScrollIntoView(row);
                    Transcript.UpdateLayout();
                }
                if (Transcript.ContainerFromItem(row)?.TranslatePoint(default, this) is { } point)
                {
                    double change = point.Y - desired.Value;
                    if (Math.Abs(change) > .5)
                        _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, _scroll.Offset.Y + change));
                }
                await Dispatcher.UIThread.InvokeAsync(Transcript.UpdateLayout, DispatcherPriority.Loaded);
            }
        }
        finally
        {
            _moving = false;
            if (chat == _chat && !chat.Following && !chat.ReadingHistory) Jump.IsVisible = true;
        }
    }
}

public sealed partial class MainWindow
{
    internal async Task ReadHistoryAsync(ChatViewModel chat, bool later = false)
    {
        if (chat.Id is not { } id || chat.LoadingHistory || chat.Removed || chat.IsGroup ||
            !(later ? chat.HasLater : chat.HasEarlier) || ViewFor(chat) is not { } view) return;
        var token = _lifetime.Token;
        var host = _host;
        var gateway = _gateway;
        var version = chat.HistoryVersion;
        bool Current() => !_closing && !token.IsCancellationRequested && host == _host && gateway == _gateway &&
            id == chat.Id && version == chat.HistoryVersion && ViewFor(chat) == view && !chat.Removed;

        chat.LoadingHistory = true;
        try
        {
            if (chat.Remote)
            {
                if (gateway == null || chat.OlderCursor is not { } cursor) return;
                var page = await gateway.ReadOlderAsync(cursor, token);
                if (!Current() || page.SessionId != id) return;
                if (page.Reset)
                {
                    if (await MountChatAsync(gateway, id, Current, resetHistory: true) != chat) return;
                    view.Follow(true);
                    chat.Warning = "The gateway history changed. Showing the latest messages.";
                    return;
                }
                await view.InsertHistoryAsync(chat, () => chat.PrependWindow(page));
                return;
            }
            var before = later ? 0 : chat.BeforeSequence;
            var after = later ? chat.AfterSequence : 0;
            var local = await Task.Run(() => host.Store.HistoryPage(id, before, after, token: token), token);
            if (!Current()) return;
            if (local == null)
            {
                MarkRemoved(chat);
                return;
            }
            if (local.Reset)
            {
                if (chat.Busy) { chat.Warning = "History changed. Reopen this chat after the current turn."; return; }
                chat.LoadWindow(local);
                view.Follow(true);
                await LoadRepliesAsync(chat);
                return;
            }
            if (chat.ReadingHistory || chat.PageLimitReached)
            {
                chat.ReadWindow(local);
                view.ShowHistoryItem(later ? chat.DisplayedItems.FirstOrDefault() : chat.DisplayedItems.LastOrDefault());
            }
            else await view.InsertHistoryAsync(chat, () => chat.PrependWindow(local));
            await LoadRepliesAsync(chat);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Current()) chat.Warning = Ui.Error(ex);
        }
        finally { chat.LoadingHistory = false; }
    }

    internal async Task LocateMessageAsync(ChatViewModel chat, long sequence)
    {
        if (chat.Id is not { } id || chat.Removed || ViewFor(chat) is not { } view) return;
        var row = chat.DisplayedItems.FirstOrDefault(item => item.Source.Sequence == sequence);
        if (row == null && chat.ReadingHistory)
        {
            row = chat.Items.FirstOrDefault(item => item.Source.Sequence == sequence);
            if (row != null) chat.ShowLatest();
        }
        if (row == null && !chat.Remote && !chat.LoadingHistory)
        {
            var token = _lifetime.Token;
            var host = _host;
            var version = chat.HistoryVersion;
            chat.LoadingHistory = true;
            try
            {
                var page = await Task.Run(() => host.Store.HistoryAround(id, sequence, token: token), token);
                if (host != _host || chat.Id != id || view != ViewFor(chat) || version != chat.HistoryVersion ||
                    token.IsCancellationRequested || chat.Removed) return;
                if (page == null) { chat.Warning = "That message is no longer available."; return; }
                chat.ReadWindow(page);
                await LoadRepliesAsync(chat);
                if (host != _host || chat.Id != id || view != ViewFor(chat) || token.IsCancellationRequested || chat.Removed) return;
                row = chat.DisplayedItems.FirstOrDefault(item => item.Source.Sequence == sequence);
            }
            finally { chat.LoadingHistory = false; }
        }
        if (row != null) view.ShowHistoryItem(row);
    }

    internal async Task LoadMessageAsync(ChatViewModel chat, ChatItem item)
    {
        if (chat.Remote || chat.Removed || !item.CanLoadFull || chat.Id is not { } id ||
            !chat.DisplayedItems.Contains(item) || chat.LoadingHistory) return;
        var host = _host;
        chat.LoadingHistory = true;
        try
        {
            var full = await Task.Run(() => host.Store.Message(id, item.Source.Sequence), _lifetime.Token);
            if (_host != host || chat.Id != id || chat.Removed || ViewFor(chat) == null) return;
            if (full == null) { chat.Warning = "That message is no longer available."; return; }
            chat.ReplacePreview(item, full);
            await LoadRepliesAsync(chat);
        }
        finally { chat.LoadingHistory = false; }
    }
}
