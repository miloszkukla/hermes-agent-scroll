using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void BusyEnter(MainWindow window, string? text = null)
    {
        window.Chat.Composer.Focus();
        if (text != null) window.KeyTextInput(text);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
    }

    [AvaloniaTheory]
    [InlineData(BusyInputMode.Queue)]
    [InlineData(BusyInputMode.Steer)]
    [InlineData(BusyInputMode.Default)]
    public Task BusyInputEnterUsesOnlyTheSelectedAction(BusyInputMode mode) => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        if (mode != BusyInputMode.Default)
        {
            chat.Draft = "/busy " + mode;
            await window.SendAsync();
            Assert.Contains(BusyInputSettings.Describe(mode), chat.Warning);
            Assert.True(window.Chat.BusyHint.IsVisible);
            Assert.Empty(chat.Draft);
        }
        else Assert.False(window.Chat.BusyHint.IsVisible);
        chat.Draft = "Pause for new input";
        var first = window.SendAsync();
        try
        {
            await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
            window.Chat.Composer.Focus();
            window.KeyTextInput("Use metric unitx");
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            BusyEnter(window, "s");
            if (mode == BusyInputMode.Queue)
            {
                await UntilAsync(() => !chat.Submitting, "Queueing did not finish.");
                Assert.Equal("Use metric units", Assert.Single(chat.LocalQueue).Text);
                Assert.Empty(chat.Draft);
                Assert.Equal("Queue · 1", chat.QueueLabel);
            }
            else
            {
                Assert.Empty(chat.LocalQueue);
                Assert.Equal("Use metric units", chat.Draft);
                Assert.Equal(mode == BusyInputMode.Steer, chat.FollowUp != null);
            }
            Assert.False(chat.Turn!.IsCancellationRequested);
        }
        finally { provider.Finish.TrySetResult(); }
        await first;
        await UntilAsync(() => !chat.Submitting, "Follow-up did not settle.");
        var users = window.Host.Store.Messages(chat.Id!).Where(row => row.Role == "user").Select(row => row.Content);
        if (mode == BusyInputMode.Default)
        {
            Assert.Equal(["Pause for new input"], users);
            Assert.Equal("Use metric units", chat.Draft);
        }
        else
        {
            Assert.Equal(["Pause for new input", "Use metric units"], users);
            Assert.Empty(chat.Draft);
        }
    });

    [AvaloniaFact]
    public Task BusyInputInterruptHoldsQueueAndRetainsTextUntilProviderExits() => WithWindowAsync(async (window, provider) =>
    {
        provider.IgnoreCancellation = true;
        var chat = window.CurrentChat;
        chat.Draft = "Pause for interrupt";
        var first = window.SendAsync();
        try
        {
            await UntilAsync(() => chat.CanSteer && provider.Streaming.Task.IsCompleted, "Initial turn did not commit.");
            BusyEnter(window, "/q add Earlier request");
            await UntilAsync(() => !chat.Submitting && chat.LocalQueue.Count == 1, "Explicit queue command did not run.");
            Assert.False(chat.Turn!.IsCancellationRequested);
            Assert.NotNull(chat.QueuePermit);
            BusyEnter(window, "Replacement request");
            Assert.True(chat.Turn!.IsCancellationRequested);
            Assert.True(chat.Busy);
            Assert.False(first.IsCompleted);
            Assert.Null(chat.QueuePermit);
            Assert.Equal("Replacement request", chat.Draft);
            BusyEnter(window);
            Assert.Single(chat.LocalQueue);
            Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
        }
        finally { provider.Finish.TrySetResult(); }
        await first;
        Assert.False(chat.Busy);
        Assert.Equal("Held · 1", chat.QueueLabel);
        Assert.Equal("Earlier request", Assert.Single(chat.LocalQueue).Text);
        Assert.Equal("Replacement request", chat.Draft);
        Frame(window, "interrupted-draft");
        await window.SendAsync();
        Assert.Equal("Replacement request", chat.Draft);
        Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
    }, host => host.BusyInput.Select(BusyInputMode.Interrupt));

    [AvaloniaFact]
    public Task BusyInputInterruptDoesNotFollowTheNextQueuedReply() => WithWindowAsync(async (window, provider) =>
    {
        provider.FinishFollowing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = window.CurrentChat;
        chat.Draft = "Pause during the first turn";
        var run = window.SendAsync();
        try
        {
            await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
            var original = chat.BusyInput;
            var cancellation = chat.Turn;
            BusyEnter(window, "/q add Pause during the next turn");
            await UntilAsync(() => !chat.Submitting && chat.LocalQueue.Count == 1, "Queue did not commit.");
            window.Chat.Composer.Focus();
            window.KeyTextInput("Replace the first turn");
            provider.Finish.TrySetResult();
            await UntilAsync(() => chat.CanSteer && chat.BusyInput != null && chat.BusyInput != original,
                "The next queued reply did not start.");
            Assert.Same(cancellation, chat.Turn);
            BusyEnter(window);
            Assert.False(chat.Turn!.IsCancellationRequested);
            Assert.Equal("Replace the first turn", chat.Draft);
            Assert.Contains("draft was kept", chat.Warning);
        }
        finally
        {
            provider.Finish.TrySetResult();
            provider.FinishFollowing.TrySetResult();
        }
        await run;
        Assert.Null(chat.BusyInput);
        Assert.Equal(2, window.Host.Store.Messages(chat.Id!).Count(row => row.Role == "user"));
    }, host => host.BusyInput.Select(BusyInputMode.Interrupt));

    [AvaloniaFact]
    public Task BusyInputFinishingBeforeEnterDoesNotStartANewTurn() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause for completion";
        var first = window.SendAsync();
        await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
        window.Chat.Composer.Focus();
        window.KeyTextInput("Wait for a new decision");
        var intent = chat.BusyInput!.Begin();
        provider.Finish.TrySetResult();
        await first;
        BusyEnter(window);
        Assert.Contains("choose Send", chat.Warning);
        await window.BusyEnterAsync(chat, intent, chat.Draft);
        Assert.Equal("Wait for a new decision", chat.Draft);
        Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
        await window.SendAsync();
        Assert.Empty(chat.Draft);
        Assert.Equal(2, window.Host.Store.Messages(chat.Id!).Count(row => row.Role == "user"));
    }, host => host.BusyInput.Select(BusyInputMode.Interrupt));

    [AvaloniaFact]
    public Task BusyInputRefusesOldDraftCommandsPastesFilesAndPausedWork() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause for refusals";
        var first = window.SendAsync();
        try
        {
            await UntilAsync(() => chat.CanSteer, "Initial turn did not commit.");
            chat.Draft = "Restored from another window";
            BusyEnter(window);
            Assert.Equal("Restored from another window", chat.Draft);
            foreach (var text in new[] { "!run", "/model other", "@file:example.md", "/q /busy steer" })
            {
                chat.Draft = "";
                BusyEnter(window, text);
                Assert.Equal(text, chat.Draft);
                Assert.False(chat.Submitting);
                Assert.Empty(chat.LocalQueue);
            }
            foreach (var paste in new[] { "Pasted text", "/q add Unreviewed command", "/busy interrupt" })
            {
                chat.Draft = "";
                await window.Clipboard!.SetTextAsync(paste);
                window.Chat.Composer.Paste();
                await UntilAsync(() => chat.Draft == paste, "Paste did not arrive.");
                Assert.True(chat.PastedInput);
                BusyEnter(window);
                Assert.Equal(paste, chat.Draft);
                Assert.Empty(chat.LocalQueue);
                Assert.Equal(BusyInputMode.Queue, window.Host.BusyInput.Current);
            }
            chat.Draft = "";
            chat.Files.Add(DraftImage);
            BusyEnter(window, "With a file");
            Assert.Single(chat.Files);
            Assert.Equal("With a file", chat.Draft);
            chat.Files.Clear();
            chat.Draft = "";
            window.Host.Pause.Engage("synthetic pause");
            BusyEnter(window, "While paused");
            Assert.Equal("While paused", chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.False(chat.Turn!.IsCancellationRequested);
        }
        finally { provider.Finish.TrySetResult(); }
        await first;
        Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
    }, host => host.BusyInput.Select(BusyInputMode.Queue));

    [AvaloniaFact]
    public Task BusyInputEndedCommandsCannotRunOnSendOrSteer() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause until ready";
        var sending = window.SendAsync();
        try
        {
            await UntilAsync(() => chat.CanSteer, "The desktop did not observe the admitted turn.");
            window.Chat.Composer.Focus();
            window.KeyTextInput("/busy interrupt");
            Assert.True(chat.BusyDraft);
        }
        finally { provider.Finish.TrySetResult(); }
        await sending;
        await window.SendAsync();
        Assert.Contains("Clear the held draft", chat.Warning);
        Assert.Equal("/busy interrupt", chat.Draft);
        await window.SteerAsync();
        Assert.Equal(BusyInputMode.Queue, window.Host.BusyInput.Current);
        Assert.Equal("/busy interrupt", chat.Draft);
        chat.Draft = "";
        chat.Draft = "/busy interrupt";
        await window.SendAsync();
        Assert.Equal(BusyInputMode.Interrupt, window.Host.BusyInput.Current);
        Assert.Single(window.Host.Store.Messages(chat.Id!), r => r.Role == "user");
    }, host => host.BusyInput.Select(BusyInputMode.Queue));

    [AvaloniaFact]
    public Task BusyInputModeCannotChangeDuringAnApprovalPrompt() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Write test note";
        var first = window.SendAsync();
        var decision = await ModalAsync(window);
        Assert.Equal("Deny", decision.Cancel.Content);
        Assert.Null(chat.BusyInput!.Begin());
        chat.Draft = "/busy interrupt";
        await window.SendAsync();
        Assert.Equal(BusyInputSettings.IdleOnly, chat.Warning);
        Assert.Equal(BusyInputMode.Queue, window.Host.BusyInput.Current);
        Assert.False(chat.Turn!.IsCancellationRequested);
        Click(decision.Cancel);
        await first;
        Assert.False(File.Exists(Path.Combine(chat.Workspace!, "note.md")));
        Assert.Equal("/busy interrupt", chat.Draft);
    }, host =>
    {
        host.Configure(host.Settings with { Workspace = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project")).FullName });
        host.BusyInput.Select(BusyInputMode.Queue);
    });
}
