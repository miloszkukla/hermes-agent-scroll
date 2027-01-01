using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Desktop.Views;
using Hermes.Routines;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task InboxDisplaysPersistentResultsAndContinuesOnlyTheOriginalChat() => WithWindowAsync(async (window, _) =>
    {
        var scheduler = window.Host.Routines;
        var job = scheduler.Create(new("Morning briefing", "Review today's build", "every 2h"));
        var result = await scheduler.RunNowAsync(job.Id, Token);
        Assert.Equal(RoutineRunStatus.Succeeded, result.Status);
        Assert.NotNull(result.SessionId);
        Assert.NotNull(window.Host.Store.Get(result.SessionId));
        Assert.Equal(1, scheduler.UnreadCount());
        window.CurrentChat.Draft = "/inbox";
        var reading = window.SendAsync();
        var inbox = await ModalAsync(window);
        Assert.True(window.InboxUnread.IsVisible);
        Frame(inbox, "inbox");
        Click(ButtonNamed(inbox, "View result"));
        var details = await ChildEditorAsync(inbox, "Routine result");
        Assert.Equal(0, scheduler.UnreadCount());
        Assert.Contains(details.Form.Children.OfType<SelectableTextBlock>(), t => t.Text == FixtureProvider.Reply);
        Click(ButtonNamed(details, "Open chat"));
        await reading;
        Assert.False(window.InboxUnread.IsVisible);
        Assert.Equal(result.SessionId, window.CurrentChat.Id);
        Assert.Contains(window.CurrentChat.Items, i => i.IsUser && i.Source.Content == job.Prompt);
        Assert.Single(window.Host.Store.List());
    });

    [AvaloniaFact]
    public Task InboxCanFilterMarkUnreadAndHandleADeletedChat() => WithWindowAsync(async (window, _) =>
    {
        var scheduler = window.Host.Routines;
        var first = scheduler.Create(new("Bluebird", "Morning notes", "every 2h"));
        var second = scheduler.Create(new("Blackbird", "Afternoon notes", "every 2h"));
        var run = await scheduler.RunNowAsync(first.Id, Token);
        await scheduler.RunNowAsync(second.Id, Token);
        window.Host.Store.Delete(run.SessionId!);
        var reading = window.InboxAsync();
        var inbox = await ModalAsync(window);
        Click(ButtonNamed(inbox, "Mark all read"));
        Assert.Equal(0, scheduler.UnreadCount());
        var search = inbox.Form.GetVisualDescendants().OfType<TextBox>()
            .Single(field => field.PlaceholderText == "Search results and routine names");
        search.Text = "Bluebird";
        await UntilAsync(() => inbox.Form.GetVisualDescendants().OfType<Button>().Count(b => b.Content is "Mark unread") == 1,
            "The routine filter did not narrow the list.");
        Click(ButtonNamed(inbox, "Mark unread"));
        Assert.Equal(run.Id, Assert.Single(scheduler.Inbox(unreadOnly: true)).Id);
        Click(ButtonNamed(inbox, "View result"));
        var details = await ChildEditorAsync(inbox, "Routine result");
        Assert.DoesNotContain(details.Actions.Children.OfType<Button>(), b => b.Content is "Open chat");
        Assert.Contains(details.Form.Children.OfType<TextBlock>(), t => t.Text == "The original chat is unavailable.");
        Click(details.Cancel);
        Click(inbox.Cancel);
        await reading;
        Assert.Null(window.CurrentChat.Id);
    });
}
