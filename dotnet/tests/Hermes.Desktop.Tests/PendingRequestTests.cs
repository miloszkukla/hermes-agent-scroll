using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.Gateway;
using Hermes.Gateway.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void RequestWorkspace(AgentHost host)
    {
        host.Configure(host.Settings with { Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project")).FullName });
        host.BusyInput.Select(BusyInputMode.Interrupt);
    }

    private static ToolCall PendingWrite => new("write", "write_file", """{"path":"parked.md","content":"Approved once"}""");
    private static ToolCall PendingQuestion => new("ask", "clarify", """
        {"questions":[{"question":"Which port?","choices":["West","East"]}]}
        """);

    private static Button? RequestBadge(MainWindow window, int count) =>
        window.RequestCenter.Content is Button badge && badge.Content as string == $"Needs input · {count}" ? badge : null;

    private static Button TabReview(MainWindow window, string name)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return Assert.Single(window.Tabs.GetVisualDescendants().OfType<Button>(), b =>
            b.Content as string == "Review" && AutomationProperties.GetName(b) == name);
    }

    [AvaloniaFact]
    public Task PendingRequestsStayInTheirTabsAndDoNotOwnTheForegroundDialog() => WithWindowAsync(async (window, provider) =>
    {
        provider.DelayedActions.Add("Pause before writing", PendingWrite);
        provider.DelayedActions.Add("Pause before asking", PendingQuestion);
        var writing = window.CurrentChat;
        writing.Draft = "Pause before writing";
        var first = window.SendAsync();
        await UntilAsync(() => writing.CanSteer, "First turn did not commit.");
        var typed = writing.BusyInput!.Begin();
        Assert.NotNull(typed);
        await window.FreshAsync();
        var asking = window.CurrentChat;
        asking.Draft = "Pause before asking";
        var second = window.SendAsync();
        await UntilAsync(() => asking.CanSteer, "Second turn did not commit.");
        await window.FreshAsync();
        var foreground = window.CurrentChat;
        provider.Finish.TrySetResult();
        await UntilAsync(() => RequestBadge(window, 2) != null, "Two chats should need input.");
        Assert.Same(foreground, window.CurrentChat);
        Assert.Empty(window.OwnedWindows);
        Assert.False(writing.BusyInput!.TryAdmit(typed, () => throw new InvalidOperationException()));
        Assert.Null(asking.BusyInput!.Begin());
        Assert.False(first.IsCompleted || second.IsCompleted);
        Frame(window, "pending-requests");

        var parked = Path.Combine(writing.Workspace!, "parked.md");
        foreground.Draft = "Write test note";
        var third = window.SendAsync();
        var now = await ModalAsync(window);
        Assert.Equal("Deny", now.Cancel.Content);
        Click(now.Cancel);
        await third;
        Assert.False(File.Exists(Path.Combine(foreground.Workspace!, "note.md")));
        Assert.False(File.Exists(parked));
        Assert.NotNull(RequestBadge(window, 2));
        foreground.Draft = "Keep this draft";
        var review = TabReview(window, "Review question for " + asking.Title);
        Click(review);
        var question = await ModalAsync(window);
        Assert.Same(asking, window.CurrentChat);
        Assert.Equal("Skip", question.Cancel.Content);
        question.Form.Children.OfType<CheckBox>().Last().IsChecked = true;
        Click(question.Accept);
        await second;
        Assert.Contains(window.Host.Store.Messages(asking.Id!), m => m.Role == "tool" && m.Content.Contains("East"));
        Assert.Equal("Keep this draft", window.Host.Store.Get(foreground.Id!)!.Draft);
        Assert.NotNull(RequestBadge(window, 1));
        Click(review);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(window.OwnedWindows);
        Assert.False(first.IsCompleted);
        await window.OpenAsync(writing.Id!);
        Assert.Empty(window.OwnedWindows);
        Assert.Null(writing.BusyInput!.Begin());
        writing.Draft = "Still editing";
        await window.BusyEnterAsync(writing, typed, writing.Draft);
        Assert.False(writing.Turn!.IsCancellationRequested);
        Assert.Equal("Still editing", writing.Draft);
        Click(RequestBadge(window, 1)!);
        var approval = await ModalAsync(window);
        Assert.Same(writing, window.CurrentChat);
        Assert.False(File.Exists(parked));
        Click(approval.Accept);
        await first;
        Assert.Equal("Approved once", File.ReadAllText(parked));
        Assert.Null(window.RequestCenter.Content);
        Assert.Equal("Still editing", writing.Draft);
        Assert.Single(window.Host.Checkpoints(writing.Id!));
    }, RequestWorkspace);

    [AvaloniaFact]
    public Task PendingRequestCancellationRetiresTheBadgeAndAReusedTabCannotAcceptIt() => WithWindowAsync(async (window, provider) =>
    {
        provider.DelayedActions.Add("Pause before stop", PendingWrite);
        var chat = window.CurrentChat;
        chat.Draft = "Pause before stop";
        var first = window.SendAsync();
        await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
        await window.FreshAsync();
        provider.Finish.TrySetResult();
        await UntilAsync(() => RequestBadge(window, 1) != null, "Missing pending request.");
        var oldBadge = RequestBadge(window, 1)!;
        chat.Turn!.Cancel();
        await first;
        Assert.Null(window.RequestCenter.Content);
        Assert.Empty(window.OwnedWindows);
        await window.OpenAsync(chat.Id!);
        var reopened = window.CurrentChat;
        Assert.NotSame(chat, reopened);
        reopened.Draft = "Another ordinary request";
        await window.SendAsync();
        Click(oldBadge);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(reopened, window.CurrentChat);
        Assert.Empty(window.OwnedWindows);
        Assert.False(File.Exists(Path.Combine(chat.Workspace!, "parked.md")));
    }, RequestWorkspace);

    [AvaloniaFact]
    public Task PendingRequestInClosedTabRemainsReachableAndCancellationWinsOverALateClick() => WithWindowAsync(async (window, provider) =>
    {
        provider.DelayedActions.Add("Pause before tab close", PendingWrite);
        var chat = window.CurrentChat;
        chat.Draft = "Pause before tab close";
        var turn = window.SendAsync();
        await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
        await window.CloseCurrentTabAsync();
        Assert.NotSame(chat, window.CurrentChat);
        provider.Finish.TrySetResult();
        await UntilAsync(() => RequestBadge(window, 1) != null, "Missing request from closed tab.");
        Click(RequestBadge(window, 1)!);
        var modal = await ModalAsync(window);
        Assert.Same(chat, window.CurrentChat);
        chat.Turn!.Cancel();
        Click(modal.Accept);
        await turn;
        Assert.False(File.Exists(Path.Combine(chat.Workspace!, "parked.md")));
        Assert.Empty(window.OwnedWindows);
        Assert.Null(window.RequestCenter.Content);
    }, RequestWorkspace);

    [AvaloniaFact]
    public Task PendingRequestLosesItsOpenSheetWhenTheFocusedChatChanges() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        provider.NextAction = PendingWrite;
        chat.Draft = "Ask for approval";
        var first = window.SendAsync();
        var initial = await ModalAsync(window);
        await window.FreshAsync();
        await UntilAsync(() => !initial.IsVisible && RequestBadge(window, 1) != null, "Old dialog is still active.");
        var file = Path.Combine(chat.Workspace!, "parked.md");
        Assert.False(File.Exists(file) || first.IsCompleted);
        Click(RequestBadge(window, 1)!);
        var replacement = await ModalAsync(window);
        Assert.NotSame(initial, replacement);
        Click(initial.Accept);
        Dispatcher.UIThread.RunJobs();
        Assert.True(replacement.IsVisible);
        Assert.False(File.Exists(file) || first.IsCompleted);
        Click(replacement.Cancel);
        await first;
        Assert.False(File.Exists(file));
    }, RequestWorkspace);

    [AvaloniaFact]
    public Task PendingRequestDoesNotMakeBackgroundBrowserAccessReviewable() => WithWindowAsync(async (window, provider) =>
    {
        var browser = await ConnectReaderAsync(window);
        var calls = new List<Uri>();
        browser.Reader.HandlerFactory = () => new BrowserFixturePage(calls);
        provider.DelayedActions.Add("Pause before browsing",
            new("browse", "browser_navigate", """{"url":"https://docs.example.org/guide"}"""));
        window.CurrentChat.Draft = "Pause before browsing";
        var reading = window.SendAsync();
        await UntilAsync(() => provider.Streaming.Task.IsCompleted, "The browser turn did not begin.");
        await window.FreshAsync();
        provider.Finish.TrySetResult();
        await UntilAsync(() => reading.IsCompleted || window.OwnedWindows.Any() || window.RequestCenter.Content != null,
            "Browser approval was not refused.");
        Assert.Null(window.RequestCenter.Content);
        Assert.Empty(window.OwnedWindows);
        await reading;
        Assert.Empty(calls);
    }, ReaderSetup);

    private static async Task PendingRefreshAsync(Peer peer, Task operation)
    {
        foreach (var _ in Enumerable.Range(0, 2))
            await peer.ResultAsync(await peer.RequestAsync("session.list"), new { sessions = Array.Empty<object>() });
        await operation;
    }

    private static async Task PendingMountAsync(MainWindow window, Peer peer, string id, int sequence = 0, object[]? prompts = null)
    {
        var open = window.OpenAsync(id);
        var mount = await peer.RequestAsync("session.resume");
        Assert.Equal(id, mount.Params.GetProperty("session_id").GetString());
        await peer.ResultAsync(mount, new
        {
            session_id = id, stored_session_id = id, subscription_id = Guid.NewGuid().ToString("N"), replay_epoch = "epoch",
            last_sequence = sequence, execution_generation = 1, revision = 5, running = true,
            messages = Array.Empty<object>(), info = new { title = id, profile_id = "default" }, prompts = prompts ?? []
        });
        await PendingRefreshAsync(peer, open);
    }

    private static object ApprovalPayload(string id, string command = "inspect") => new
    {
        prompt_id = id, execution_generation = 1, kind = "approval", choices = new[] { "once", "deny" }, command
    };

    private static Task AskPermissionAsync(Peer peer, string chat, int sequence, string id) => peer.EventAsync(new
    {
        type = "approval.request", session_id = chat, execution_generation = 1, seq = sequence, replay_epoch = "epoch",
        payload = ApprovalPayload(id)
    });

    [AvaloniaFact]
    public async Task PendingRequestCapacityRefusesOverflowAndANewGenerationRetiresAllOldQuestions()
    {
        await using var server = await TestGateway.StartAsync();
        await WithWindowAsync(async (window, _) =>
        {
            var client = new GatewayClient();
            var peer = await server.ConnectAsync(client);
            await PendingRefreshAsync(peer, window.UseGatewayAsync(client));
            await PendingMountAsync(window, peer, "chat");
            await PendingRefreshAsync(peer, window.FreshAsync());
            for (int i = 1; i <= 9; i++) await AskPermissionAsync(peer, "chat", i, $"approval-{i}");
            var overflow = await peer.RequestAsync("approval.respond");
            Assert.Equal("approval-9", overflow.Params.GetProperty("prompt_id").GetString());
            Assert.Equal("deny", overflow.Params.GetProperty("choice").GetString());
            await peer.ResultAsync(overflow, new { prompt_id = "approval-9", status = "resolved" });
            Assert.Empty(window.OwnedWindows);
            var stale = Assert.IsType<Button>(RequestBadge(window, 8));
            await peer.EventAsync(new
            {
                type = "message.start", session_id = "chat", execution_generation = 2,
                replay_epoch = "epoch", seq = 10, payload = new { text = "New turn" }
            });
            await UntilAsync(() => window.RequestCenter.Content == null, "Old requests survived a generation change.");
            Click(stale);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.CurrentChat.Id);
            Assert.Empty(window.OwnedWindows);
            await PendingRefreshAsync(peer, window.FreshAsync());
        });
    }

    [AvaloniaFact]
    public async Task PendingRequestsWithMatchingRemoteIdsRemainIndependentAndOldButtonsCannotAnswerAReplacement()
    {
        await using var server = await TestGateway.StartAsync();
        await WithWindowAsync(async (window, _) =>
        {
            var client = new GatewayClient();
            var peer = await server.ConnectAsync(client);
            await PendingRefreshAsync(peer, window.UseGatewayAsync(client));
            await PendingMountAsync(window, peer, "First");
            await PendingMountAsync(window, peer, "Second");
            await PendingRefreshAsync(peer, window.FreshAsync());
            await AskPermissionAsync(peer, "First", 1, "same");
            await AskPermissionAsync(peer, "Second", 1, "same");
            await UntilAsync(() => RequestBadge(window, 2) != null, "Prompt IDs are scoped to a chat.");
            var stale = TabReview(window, "Review approval for First");
            var settled = TabReview(window, "Review approval for Second");
            await peer.EventAsync(new
            {
                type = "approval.settled", session_id = "Second", execution_generation = 1, seq = 2,
                replay_epoch = "epoch", payload = new { prompt_id = "same" }
            });
            await UntilAsync(() => RequestBadge(window, 1) != null, "Settled request stayed visible.");
            Click(settled);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.CurrentChat.Id);
            Assert.Empty(window.OwnedWindows);
            await PendingMountAsync(window, peer, "First", 1, [ApprovalPayload("same", "review new work")]);
            await UntilAsync(() => RequestBadge(window, 1) != null, "Remount lost the new prompt.");
            Assert.Equal("First", window.CurrentChat.Id);
            Click(stale);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.OwnedWindows);
            Click(TabReview(window, "Review approval for First"));
            var approval = await ModalAsync(window);
            Assert.Contains(approval.Form.Children.OfType<SelectableTextBlock>(), t => t.Text == "review new work");
            Click(approval.Accept);
            var reply = await peer.RequestAsync("approval.respond");
            Assert.Equal("once", reply.Params.GetProperty("choice").GetString());
            Assert.Equal("same", reply.Params.GetProperty("prompt_id").GetString());
            Assert.Equal("First", reply.Params.GetProperty("session_id").GetString());
            await peer.ResultAsync(reply, new { prompt_id = "same", status = "resolved" });
            Assert.Null(window.RequestCenter.Content);
        });
    }

    [AvaloniaFact]
    public async Task PendingRequestWithdrawnOrDisconnectedCannotSendAndCannotReappearOnTheNextOwner()
    {
        await using var server = await TestGateway.StartAsync();
        await WithWindowAsync(async (window, _) =>
        {
            await using var first = new GatewayClient();
            var peer = await server.ConnectAsync(first);
            await PendingRefreshAsync(peer, window.UseGatewayAsync(first));
            await PendingMountAsync(window, peer, "chat");
            await PendingRefreshAsync(peer, window.FreshAsync());
            Task AskAsync(string id) => peer.SendAsync(new
            {
                jsonrpc = "2.0", method = "clarify", id, @params = new
                {
                    session_id = "chat", questions = new[]
                    {
                        new { qid = "one", question = "Which?", choices = new[] { "North", "South" } },
                        new { qid = "two", question = "When?", choices = new[] { "Today", "Tomorrow" } }
                    }
                }
            });
            await AskAsync("old");
            await UntilAsync(() => RequestBadge(window, 1) != null, "Server request was lost.");
            var old = RequestBadge(window, 1)!;
            Click(old);
            var firstSheet = await ModalAsync(window);
            firstSheet.Form.Children.OfType<CheckBox>().First().IsChecked = true;
            Click(firstSheet.Accept);
            var secondSheet = await ModalAsync(window);
            Assert.NotSame(firstSheet, secondSheet);
            await peer.EventAsync(new { type = "request.cancel", payload = new { id = "old" } });
            await UntilAsync(() => !secondSheet.IsVisible, "Withdrawal did not close the current question.");
            Assert.Empty(window.OwnedWindows);
            Click(old);
            await PendingRefreshAsync(peer, window.FreshAsync());
            await AskAsync("again");
            await UntilAsync(() => RequestBadge(window, 1) != null, "Second request was lost.");
            var disconnected = RequestBadge(window, 1)!;
            peer.Abort();
            await UntilAsync(() => !first.IsConnected && window.RequestCenter.Content == null, "Disconnect kept a live review.");
            var client = new GatewayClient();
            var opening = client.ConnectAsync(server.Endpoint, "new-owner", Token);
            var next = await server.HandshakeAsync("new-owner", instance: "replacement");
            await opening;
            await PendingRefreshAsync(next, window.UseGatewayAsync(client));
            await PendingMountAsync(window, next, "chat", prompts: [ApprovalPayload("again")]);
            await UntilAsync(() => RequestBadge(window, 1) != null, "New owner prompt missing.");
            Click(disconnected);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.OwnedWindows);
            Click(RequestBadge(window, 1)!);
            var valid = await ModalAsync(window);
            Click(valid.Cancel);
            var refusal = await next.RequestAsync("approval.respond");
            Assert.Equal("deny", refusal.Params.GetProperty("choice").GetString());
            await next.ResultAsync(refusal, new { prompt_id = "again", status = "resolved" });
        });
    }
}
