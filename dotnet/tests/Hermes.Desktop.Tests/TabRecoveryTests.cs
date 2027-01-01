using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void RecoveryChord(MainWindow window, PhysicalKey key, bool shift = false)
    {
        var modifiers = RawInputModifiers.Control | (shift ? RawInputModifiers.Shift : RawInputModifiers.None);
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
    }

    private static Button ArchiveAction(MainWindow window, string name = "Undo")
    {
        window.UpdateLayout();
        return Assert.Single(window.ArchiveNotice.GetVisualDescendants().OfType<Button>(),
            button => button.Content as string == name);
    }

    [AvaloniaFact]
    public Task TabRecoveryReopensLatestAtOriginalPositionAndLoadsCurrentDraft() => WithWindowAsync(async (window, _) =>
    {
        var store = window.Host.Store;
        var a = window.Host.CreateInteractiveChat("First");
        var b = window.Host.CreateInteractiveChat("Second");
        var c = window.Host.CreateInteractiveChat("Third");
        await window.OpenAsync(a.Id);
        await window.OpenAsync(b.Id);
        await window.OpenAsync(c.Id);
        await window.OpenAsync(b.Id);
        window.CurrentChat.Draft = "saved version";
        await window.CloseCurrentTabAsync();
        Assert.Equal(c.Id, window.CurrentChat.Id);
        using var peer = new AgentHost(window.Host.Profile);
        peer.Store.SaveDraft(b.Id, "newer version");
        peer.Store.Rename(b.Id, "Recent title");
        peer.Store.EnqueueInput(b.Id, "requires review", []);
        await window.ReopenClosedTabAsync();
        Assert.Equal(b.Id, window.CurrentChat.Id);
        Assert.Equal("newer version", window.Chat.Composer.Text);
        Assert.Equal("Recent title", window.CurrentChat.Title);
        Assert.Equal("Held · 1", window.CurrentChat.QueueLabel);
        Assert.Null(window.CurrentChat.QueuePermit);
        Assert.Empty(store.Messages(b.Id));
        await window.NextTabAsync(1);
        Assert.Equal(c.Id, window.CurrentChat.Id);
        await window.NextTabAsync(-1);
        Assert.Equal(b.Id, window.CurrentChat.Id);
        Assert.Equal(3, store.List().Count);
    });

    [AvaloniaFact]
    public Task TabRecoveryHonorsCurrentDraftConflictAndRetriesWithoutRecreatingChats() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var first = host.CreateInteractiveChat("current");
        var other = host.CreateInteractiveChat("closed");
        await window.OpenAsync(first.Id);
        await window.OpenAsync(other.Id);
        await window.CloseCurrentTabAsync();
        window.CurrentChat.Draft = "my edit";
        host.Store.SaveDraft(first.Id, "their edit");
        await Assert.ThrowsAsync<InvalidOperationException>(window.ReopenClosedTabAsync);
        Assert.Equal(first.Id, window.CurrentChat.Id);
        Assert.True(window.CurrentChat.DraftConflict);
        Assert.Equal("my edit", window.CurrentChat.Draft);
        Assert.Equal("their edit", host.Store.Get(first.Id)!.Draft);
        window.CurrentChat.Draft = "their edit";
        await window.ReopenClosedTabAsync();
        Assert.Equal(other.Id, window.CurrentChat.Id);
        await window.CloseCurrentTabAsync();
        host.DeleteChat(other.Id);
        var sameName = host.CreateInteractiveChat(other.Title);
        await window.ReopenClosedTabAsync();
        Assert.Equal(first.Id, window.CurrentChat.Id);
        Assert.NotEqual(sameName.Id, window.CurrentChat.Id);
        Assert.Equal(2, host.Store.List().Count);
    });

    [AvaloniaFact]
    public Task TabRecoverySkipsSharedArchivedAndAlreadyReopenedChats() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var first = host.CreateInteractiveChat("oldest");
        var second = host.CreateInteractiveChat("open again");
        var third = host.CreateInteractiveChat("now archived");
        var shared = host.Store.Create("api", apiManaged: true);
        foreach (var chat in new[] { first, second, third, shared })
        {
            await window.OpenAsync(chat.Id);
            await window.CloseCurrentTabAsync();
        }
        await window.OpenAsync(second.Id);
        host.ArchiveChat(third.Id, true);
        await window.ReopenClosedTabAsync();
        Assert.Equal(first.Id, window.CurrentChat.Id);
        await window.ReopenClosedTabAsync();
        Assert.Equal(first.Id, window.CurrentChat.Id);
        Assert.True(host.Store.Get(third.Id)!.Archived);
        Assert.True(host.Store.Get(shared.Id)!.ApiManaged);
    });

    [AvaloniaFact]
    public Task TabRecoveryUndoTargetsOneSpecificArchiveAndRejectsSupersededButtons() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var a = host.CreateInteractiveChat("One");
        var b = host.CreateInteractiveChat("Two");
        await window.OpenAsync(a.Id);
        window.CurrentChat.Draft = "private draft";
        await window.ArchiveForUndoAsync(host.Sessions.Capture(a.Id));
        var undoA = ArchiveAction(window);
        Assert.Null(window.CurrentChat.Id);
        Assert.True(host.Store.Get(a.Id)!.Archived);
        await window.ArchiveForUndoAsync(host.Sessions.Capture(b.Id));
        var undoB = ArchiveAction(window);
        Frame(window, "undo-archive");
        Click(undoA);
        await UntilAsync(() => window.ArchiveNotice.IsEnabled && host.Store.Get(a.Id)?.Archived == false,
            "The specific archive did not restore.");
        Assert.True(host.Store.Get(b.Id)!.Archived);
        Assert.Equal("private draft", host.Store.Get(a.Id)!.Draft);
        Assert.Same(undoB, ArchiveAction(window));
        await window.ArchiveForUndoAsync(host.Sessions.Capture(a.Id));
        Assert.True(host.Store.Get(a.Id)!.Archived);
        Click(undoA);
        Assert.True(host.Store.Get(a.Id)!.Archived);
        await window.UndoLastArchiveAsync();
        Assert.False(host.Store.Get(a.Id)!.Archived);
        Assert.True(host.Store.Get(b.Id)!.Archived);
        await window.UndoLastArchiveAsync();
        Assert.False(host.Store.Get(b.Id)!.Archived);
        Assert.Null(window.CurrentChat.Id);
        Assert.Empty(host.Store.Messages(a.Id));
    });

    [AvaloniaFact]
    public Task TabRecoveryKeysLeaveTextUndoAndOpenSheetsAlone() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var closed = host.CreateInteractiveChat("closed");
        var archived = host.CreateInteractiveChat("archived");
        await window.OpenAsync(closed.Id);
        await window.CloseCurrentTabAsync();
        await window.ArchiveForUndoAsync(host.Sessions.Capture(archived.Id));
        window.Chat.Composer.Focus();
        window.KeyTextInput("editor text");
        RecoveryChord(window, PhysicalKey.T, shift: true);
        Assert.Null(window.CurrentChat.Id);
        Assert.Equal("editor text", window.CurrentChat.Draft);
        RecoveryChord(window, PhysicalKey.Z);
        Assert.True(host.Store.Get(archived.Id)!.Archived);
        Assert.Empty(window.CurrentChat.Draft);
        RecoveryChord(window, PhysicalKey.Z);
        Assert.True(host.Store.Get(archived.Id)!.Archived);
        RecoveryChord(window, PhysicalKey.K);
        var picker = await ModalAsync(window);
        await window.UndoLastArchiveAsync();
        await window.ReopenClosedTabAsync();
        Assert.True(host.Store.Get(archived.Id)!.Archived);
        Assert.Null(window.CurrentChat.Id);
        Click(picker.Cancel);
        await UntilAsync(() => !picker.IsVisible, "Command center remained open.");
        window.NewChatButton.Focus();
        RecoveryChord(window, PhysicalKey.Z);
        await UntilAsync(() => window.ArchiveNotice.IsEnabled && host.Store.Get(archived.Id)?.Archived == false,
            "Undo was not applied.");
        window.NewChatButton.Focus();
        RecoveryChord(window, PhysicalKey.T, shift: true);
        await UntilAsync(() => window.CurrentChat.Id == closed.Id, "Closed chat did not reopen.");
    });

    [AvaloniaFact]
    public Task TabRecoveryPickerTargetsTheReviewedEntryWhileLaterArchivesRemainPending() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var a = host.CreateInteractiveChat("First");
            var b = host.CreateInteractiveChat("Later");
            await window.ArchiveForUndoAsync(host.Sessions.Capture(a.Id));
            await window.ArchiveForUndoAsync(host.Sessions.Capture(b.Id));
            Click(ArchiveAction(window, "Recent…"));
            var picker = await ModalAsync(window);
            var choices = Assert.Single(picker.Form.Children.OfType<ListBox>());
            choices.SelectedIndex = 1;
            Assert.Equal("2. First", choices.SelectedItem);
            Click(picker.Accept);
            await UntilAsync(() => window.ArchiveNotice.IsEnabled && host.Store.Get(a.Id)?.Archived == false,
                "The selected archive did not restore.");
            Assert.True(host.Store.Get(b.Id)!.Archived);
            host.ArchiveChat(b.Id, false);
            host.ArchiveInteractiveChat(b.Id, true);
            await window.UndoLastArchiveAsync();
            Assert.True(host.Store.Get(b.Id)!.Archived);
            Assert.Contains("archive changed", window.CurrentChat.Warning);
            Assert.False(window.ArchiveNotice.IsVisible);
        });

    [AvaloniaFact]
    public Task TabRecoveryKeepsOnlyFiftyClosedAndTenArchivedPrivateChats() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var ids = Enumerable.Range(0, 51).Select(n => host.CreateInteractiveChat($"Entry {n}").Id).ToArray();
        foreach (var id in ids)
        {
            await window.OpenAsync(id);
            await window.CloseCurrentTabAsync();
        }
        foreach (var id in ids.Skip(1)) host.DeleteChat(id);
        await window.ReopenClosedTabAsync();
        Assert.Null(window.CurrentChat.Id);
        Assert.NotNull(host.Store.Get(ids[0]));
        var archive = Enumerable.Range(0, 11).Select(n => host.CreateInteractiveChat($"Closed {n}").Id).ToArray();
        foreach (var id in archive) await window.ArchiveForUndoAsync(host.Sessions.Capture(id));
        for (int i = 0; i < 11; i++) await window.UndoLastArchiveAsync();
        Assert.Equal(archive[0], Assert.Single(host.Store.List(archived: true)).Id);
    });

    [AvaloniaFact]
    public Task TabRecoverySkipsAClosingActiveTurnAndNeverRestoresItsApproval() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause during close";
        var turn = window.SendAsync();
        try
        {
            await UntilAsync(() => chat.CanSteer, "Turn did not start.");
            await window.CloseCurrentTabAsync();
            Assert.NotSame(chat, window.CurrentChat);
            await window.ReopenClosedTabAsync();
            Assert.Null(window.CurrentChat.Id);
            Assert.True(chat.Busy);
            Assert.False(chat.Turn!.IsCancellationRequested);
        }
        finally { provider.Finish.TrySetResult(); }
        await turn;
        await window.ReopenClosedTabAsync();
        Assert.Null(window.CurrentChat.Id);
        Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
    });

    [AvaloniaFact]
    public Task TabRecoveryForgetsHandlesOnProfileSwitchEvenWhenSwitchingBack() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var closed = host.CreateInteractiveChat("closed");
        var archived = host.CreateInteractiveChat("archived");
        await window.OpenAsync(closed.Id);
        await window.CloseCurrentTabAsync();
        await window.ArchiveForUndoAsync(host.Sessions.Capture(archived.Id));
        var stale = ArchiveAction(window);
        await window.SwitchProfileAsync("other");
        Assert.False(window.ArchiveNotice.IsVisible);
        Click(stale);
        await window.SwitchProfileAsync("default");
        Click(stale);
        await window.UndoLastArchiveAsync();
        await window.ReopenClosedTabAsync();
        Assert.True(window.Host.Store.Get(archived.Id)!.Archived);
        Assert.Null(window.CurrentChat.Id);
    });
}
