using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task UnreadSidebarObservesClosedChatsAndBindsMarkReadToTheMenuReply() => WithWindowAsync(async (window, _) =>
    {
        Assert.Null(window.CurrentChat.Id);
        using var peer = new SessionStore(window.Host.Profile.SessionsPath);
        string id = peer.Create("Work in another client").Id;
        var first = peer.Append(id, new("assistant", "Done"));
        ChatRow? Row() => window.Recent.Items.OfType<ChatRow>().FirstOrDefault(row => row.Id == id);
        await UntilAsync(() => Row()?.UnreadSequence == first.Sequence, "A new reply in a closed chat was missed.");
        var row = Row()!;
        Assert.Equal("NEW", row.Age);
        Frame(window, "unread-sidebar");
        var button = new Button { DataContext = row };
        List<(string Label, Action Invoke)> actions = [];
        window.AddReadActions(actions, button, id);
        var second = peer.Append(id, new("assistant", "Another reply"));
        actions.Single(action => action.Label == "Mark read").Invoke();
        await UntilAsync(() => Row()?.UnreadSequence == second.Sequence, "A stale action swallowed a later reply.");
        Assert.Equal(second.Sequence, peer.UnreadCompletion(id));
        actions.Clear();
        button.DataContext = Row();
        window.AddReadActions(actions, button, id);
        actions.Single(action => action.Label == "Mark read").Invoke();
        await UntilAsync(() => Row() is { Unread: false }, "The reply did not clear from the sidebar.");
        Assert.Null(peer.UnreadCompletion(id));
        Assert.Null(window.CurrentChat.Id);
        var third = peer.Append(id, new("assistant", "A later update"));
        await UntilAsync(() => Row()?.UnreadSequence == third.Sequence, "An unseen update was missed.");
        Assert.True(peer.MarkCompletionRead(id, third.Sequence));
        await UntilAsync(() => Row() is { Unread: false }, "Another client's read did not update this sidebar.");
    });

    [AvaloniaFact]
    public Task UnreadRepliesRequireTheForegroundPaneAndARestoredWindow() => WithWindowAsync(async (window, _) =>
    {
        string left = window.Host.CreateChat("Left").Id;
        string right = window.Host.CreateChat("Right").Id;
        await window.OpenAsync(left);
        await window.SplitAsync(right);
        window.WindowState = WindowState.Minimized;
        using var peer = new SessionStore(window.Host.Profile.SessionsPath);
        var background = peer.Append(left, new("assistant", "Left reply"));
        var active = peer.Append(right, new("assistant", "Right reply"));
        await UntilAsync(() => window.CurrentChat.LastSequence == active.Sequence, "Right reply did not load.");
        await window.ObservePanesAsync();
        Assert.Equal(background.Sequence, peer.UnreadCompletion(left));
        Assert.Equal(active.Sequence, peer.UnreadCompletion(right));
        window.WindowState = WindowState.Normal;
        window.Activate();
        Frame(window, "unread-split");
        Assert.True(window.IsActive);
        await UntilAsync(() => peer.UnreadCompletion(right) == null, "A visible answer stayed unread.");
        Assert.Equal(background.Sequence, peer.UnreadCompletion(left));
        window.OtherPane!.Composer.Focus();
        await UntilAsync(() => window.CurrentChat.Id == left, "Left side did not receive focus.");
        await UntilAsync(() => peer.UnreadCompletion(left) == null, "A newly focused answer stayed unread.");
    });

    [AvaloniaFact]
    public Task UnreadRepliesWaitWhileReadingAnOlderPageOrScrollingUp() => WithWindowAsync(async (window, _) =>
    {
        using var peer = new SessionStore(window.Host.Profile.SessionsPath);
        string id = peer.Create("Older pages").Id;
        var history = peer.AppendBatch(id, SavedConversation(180));
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        await window.LocateMessageAsync(chat, history[2].Sequence);
        Assert.True(chat.ReadingHistory);
        var answer = peer.Append(id, new("assistant", "Live answer"));
        await UntilAsync(() => chat.LastSequence == answer.Sequence, "The live reply did not load.");
        await window.ObservePanesAsync();
        Assert.True(chat.ReadingHistory);
        Assert.Equal(answer.Sequence, peer.UnreadCompletion(id));
        Click(window.Chat.ReturnToLive);
        Frame(window, "unread-latest");
        window.Chat.FindItem(chat.Items[3]);
        Frame(window, "unread-earlier");
        Assert.False(chat.Following);
        await window.ObservePanesAsync();
        Assert.Equal(answer.Sequence, peer.UnreadCompletion(id));
        window.Chat.Follow(true);
        await UntilAsync(() => peer.UnreadCompletion(id) == null, "Returning to the latest reply did not mark it read.");
    });

    [AvaloniaFact]
    public Task UnreadRepliesRequireTheActualAnswerAndAnActiveWindow() => WithWindowAsync(async (window, _) =>
    {
        string id = window.Host.CreateChat("A long reply").Id;
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        using var peer = new SessionStore(window.Host.Profile.SessionsPath);
        var answer = peer.Append(id, new("assistant", new string('a', 500)));
        chat.LoadWindow(peer.HistoryPage(id, maxBytes: 128, token: Token)!);
        window.Chat.Follow(true);
        Frame(window, "unread-preview");
        var preview = Assert.Single(chat.Items);
        Assert.True(preview.Preview);
        await window.ObservePanesAsync();
        Assert.Equal(answer.Sequence, peer.UnreadCompletion(id));
        var settings = window.SettingsAsync();
        var dialog = await ModalAsync(window);
        await window.LoadMessageAsync(chat, preview);
        Assert.False(Assert.Single(chat.Items).Preview);
        window.Chat.Follow(true);
        Frame(window, "unread-under-dialog");
        await window.ObservePanesAsync();
        Assert.Equal(answer.Sequence, peer.UnreadCompletion(id));
        Click(dialog.Cancel);
        await settings;
        window.Activate();
        await UntilAsync(() => peer.UnreadCompletion(id) == null, "A full reply remained unread after returning.");
    });

    [AvaloniaFact]
    public Task UnreadProfileConfirmationExcludesArchivedChatsAndProtectsLaterReplies() => WithWindowAsync(async (window, _) =>
    {
        using var peer = new SessionStore(window.Host.Profile.SessionsPath);
        string current = peer.Create("Active").Id, archived = peer.Create("History").Id;
        peer.Append(current, new("assistant", "First"));
        peer.Append(archived, new("assistant", "Older"));
        peer.Archive(archived, true);
        var other = peer.Create("Other").Id;
        peer.Append(other, new("assistant", "A different answer"));
        var cancelled = window.MarkAllPrivateReadAsync();
        var dialog = await ModalAsync(window);
        Click(dialog.Cancel);
        await cancelled;
        Assert.Equal(2, peer.ReviewUnread().Count);

        var marking = window.MarkAllPrivateReadAsync();
        dialog = await ModalAsync(window);
        var detail = Assert.Single(dialog.Form.Children.OfType<TextBlock>()).Text;
        Assert.Contains("2 private chats", detail);
        Assert.Contains("unarchived", detail);
        Assert.Contains(window.Host.Profile.Name, detail);
        Frame(dialog, "unread-all");
        var later = peer.Append(current, new("assistant", "Newer"));
        Click(dialog.Accept);
        await marking;
        Assert.Null(peer.UnreadCompletion(archived));
        Assert.Null(peer.UnreadCompletion(other));
        Assert.Equal(later.Sequence, peer.UnreadCompletion(current));
        Assert.Equal(1, peer.ReviewUnread().Count);
    });
}
