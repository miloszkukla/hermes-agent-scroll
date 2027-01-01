using Avalonia.Controls;
using Avalonia.Interactivity;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string ReplyHint = "Use plain text in an idle private chat with its usual model. Remove the quote before using commands, files or another mode.";

    private bool CanReply(ChatViewModel chat, AgentHost host) =>
        CanManageProfile(chat, host) && !_settingsOpen && !chat.Submitting && chat.Id != null &&
        !chat.BrowsingInput && !chat.DraftConflict && !chat.BusyDraft && !chat.WorkingElsewhere &&
        !chat.HasBrowser && chat.Fast == null && chat.Reasoning == null && chat.Files.Count == 0 &&
        !chat.NeedsProviderReview && chat.LocalQueue.Count == 0 && chat.QueuePermit == null &&
        chat.SavingInput is not { IsCompleted: false } && !_host.ChatInUse(chat.Id);

    internal async Task ChooseReplyAsync(ChatViewModel chat, ChatItem item)
    {
        var host = _host;
        if (!CanReply(chat, host) || !item.CanReply || item.Interrupted || !chat.DisplayedItems.Contains(item) ||
            _questions.CurrentCount == 0 || OwnedWindows.Any(w => w.IsVisible))
            throw new InvalidOperationException(ReplyHint);
        if (!chat.HasReplyTarget && _open.Values.Count(c => c.HasReplyTarget) >= 8)
            throw new InvalidOperationException("Send or remove a quote in another chat first.");
        var id = chat.Id!;
        var draft = chat.Draft;
        var old = chat.ReplyTarget;
        var token = _lifetime.Token;
        bool Current() => !token.IsCancellationRequested && CanReply(chat, host) && chat.Id == id && chat.Draft == draft &&
            chat.ReplyTarget == old && chat.DisplayedItems.Contains(item) && !item.Interrupted;
        var sheet = new Sheet("Quote a message", old == null ? "Use quote" : "Replace quote", 660, 580);
        var source = Ui.Input(item.Source.Content, "Original message", 8);
        source.IsReadOnly = true;
        source.IsUndoEnabled = false;
        // Moving focus to Use quote must not expand the excerpt to the entire message.
        source.ClearSelectionOnLostFocus = false;
        source.IsInactiveSelectionHighlightEnabled = true;
        sheet.Form.Children.Add(Ui.Field(item.IsUser ? "Your message" : "Hermes response", source,
            "Select part of the text or leave it unselected to quote the beginning."));
        var preview = Ui.Label("");
        var excerpt = Ui.Field("Quote sent with your next reply", preview,
            "Up to 240 characters. The quote stays in this chat. The model receives it with this turn only.");
        sheet.Form.Children.Add(excerpt);
        sheet.Form.Children.Add(Ui.Label("This step sends nothing. Removing the quote keeps your draft.", "muted"));
        string Selection() => source.SelectionStart == source.SelectionEnd ? item.Source.Content : source.SelectedText ?? "";
        void ShowSelection()
        {
            preview.Text = AgentHost.ReplyExcerpt(Selection());
            sheet.Accept.IsEnabled = !string.IsNullOrWhiteSpace(preview.Text);
        }
        source.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
                ShowSelection();
        };
        ShowSelection();
        ReplySelection? selected = null;
        sheet.Save = async () =>
        {
            if (!Current()) throw new InvalidOperationException(ReplyHint);
            var text = Selection();
            var quote = await Task.Run(() => host.PrepareReply(id, item.Source, text), token);
            if (!Current() || text != Selection() || quote.Excerpt != preview.Text)
                throw new InvalidOperationException("The selected text or chat changed. Review the quote again.");
            selected = quote;
        };
        if (!await sheet.OpenAsync(this, sheet.Cancel, token) || selected == null || !Current()) return;
        chat.ReplyTarget = selected;
        chat.Warning = null;
        Chat.Composer.Focus();
    }

    private async Task SendReplyAsync(ChatViewModel chat, ReplySelection reply, bool direct)
    {
        var text = chat.Draft;
        if (!direct || !CanReply(chat, _host) || chat.Id != reply.SessionId || _questions.CurrentCount == 0 ||
            OwnedWindows.Any(w => w.IsVisible) || string.IsNullOrWhiteSpace(text) || text.TrimStart().StartsWith('/') ||
            LiveReplyShare.ContainsInvitation(text) || WorkspaceReferences.HasReferences(text) || AttachedContext.IsExpanded(text))
        {
            chat.Warning = ReplyHint;
            return;
        }
        if (HoldNewWork(chat) || !PrepareLocalChat(chat)) return;
        await RunLocalTurnsAsync(chat, new ChatMessage("user", text), text, reply: reply);
    }

    // The local projection is decorative. Never reconstruct send authority from a stored quote.
    private async Task LoadRepliesAsync(ChatViewModel chat)
    {
        if (_closing || chat.Remote || chat.IsGroup || chat.ApiManaged || chat.Removed || chat.Id is not { } id) return;
        var items = chat.DisplayedItems.Where(item => item.IsUser && !item.LoadedReply && !item.Preview &&
            !item.IsStreaming && item.Source.Sequence > 0).Take(512).ToArray();
        if (items.Length == 0) return;
        var host = _host;
        var token = _lifetime.Token;
        var replies = await Task.Run(() => host.Replies(id, items.Select(item => item.Source.Sequence).ToArray()), token);
        if (token.IsCancellationRequested || _closing || _host != host || chat.Id != id || chat.Removed) return;
        foreach (var item in items)
            item.ShowReply(replies.GetValueOrDefault(item.Source.Sequence));
    }
}

public sealed partial class ChatView
{
    private void ChooseReply(object? sender, RoutedEventArgs e)
    {
        if (_chat is { } chat && sender is Button { DataContext: ChatItem item })
            Owner.Run(() => Owner.ChooseReplyAsync(chat, item));
    }

    private void VisitReply(object? sender, RoutedEventArgs e)
    {
        if (_chat is { Remote: false, IsGroup: false, ApiManaged: false } chat &&
            sender is Button { DataContext: ChatItem { Reply: { } target } item } && chat.DisplayedItems.Contains(item))
            Owner.Run(() => Owner.LocateMessageAsync(chat, target.SourceSequence));
    }

    private void CancelReply(object? sender, RoutedEventArgs e)
    {
        if (_chat is not { Busy: false, Submitting: false } chat) return;
        chat.ReplyTarget = null;
        Composer.Focus();
    }
}
