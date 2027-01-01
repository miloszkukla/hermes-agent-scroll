using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static void InputKey(MainWindow window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.Chat.Composer.Focus();
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
    }

    [AvaloniaFact]
    public Task DesktopInputHistoryReturnsToUnsentTextSelectionAndFiles() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var id = host.CreateChat("Reading notes").Id;
        host.Store.AppendBatch(id, [
            new("user", "Find the best sources."), new("assistant", "Start with the three references."),
            new("user", "Summarize the findings."), new("assistant", "The first two studies agree.")
        ]);
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        var editor = window.Chat.Composer;
        var pending = new ChatAttachment("pending.md", "text/plain", "b2xk");
        chat.Files.Add(pending);
        chat.Draft = "Draft my own conclusion.";
        editor.Focus();
        editor.CaretIndex = 5;
        InputKey(window, PhysicalKey.ArrowUp);
        Assert.False(chat.BrowsingInput);
        editor.SelectionStart = 2;
        editor.SelectionEnd = 8;
        InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        Assert.Equal("Summarize the findings.", editor.Text);
        Assert.Equal("Draft my own conclusion.", chat.Draft);
        Assert.False(window.Chat.Attachments.IsVisible);
        await Assert.ThrowsAsync<InvalidOperationException>(window.AttachAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(window.PasteImageAsync);
        editor.Text = "Summarize the findings in a table.";
        editor.CaretIndex = 7;
        InputKey(window, PhysicalKey.ArrowUp);
        Assert.Equal("Find the best sources.", editor.Text);
        editor.Text = "Which publications have open data?";
        InputKey(window, PhysicalKey.ArrowDown);
        Assert.Equal("Summarize the findings in a table.", editor.Text);
        Assert.Equal(7, editor.CaretIndex);
        Frame(window, "desktop-input-history");
        InputKey(window, PhysicalKey.ArrowDown);
        Assert.Equal("Draft my own conclusion.", editor.Text);
        Assert.Equal(2, editor.SelectionStart);
        Assert.Equal(8, editor.SelectionEnd);
        Assert.Same(pending, Assert.Single(chat.Files));
        InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        Assert.Equal("Summarize the findings in a table.", editor.Text);
        InputKey(window, PhysicalKey.ArrowUp);
        Assert.Equal("Which publications have open data?", editor.Text);
        InputKey(window, PhysicalKey.Escape);
        Assert.Equal(chat.Draft, editor.Text);
        Assert.False(chat.BrowsingInput);
        Assert.Empty(window.OwnedWindows);
        Assert.Equal(4, host.Store.Messages(id).Count);
        chat.Files.Clear();
    });

    [AvaloniaFact]
    public Task DesktopInputHistoryTracksIdsAcrossPagingAndNewMessagesEvenWithRepeatedText() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Duplicate questions").Id;
            var rows = host.Store.AppendBatch(id, Enumerable.Range(1, 53)
                .SelectMany(i => new ChatMessage[] { new("user", "Ask again"), new("assistant", $"Answer {i}") }).ToArray());
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            var editor = window.Chat.Composer;
            Assert.Equal(80, chat.Items.Count);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal(rows[^2].Sequence, chat.Recalling?.Sequence);
            editor.Text = "An edit for the old newest prompt";
            await window.ReadHistoryAsync(chat);
            Assert.Equal(106, chat.Items.Count);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal(rows[^4].Sequence, chat.Recalling?.Sequence);
            Assert.Equal("Ask again", editor.Text);
            var incoming = host.Store.AppendBatch(id, [new("user", "A later question"), new("assistant", "A later answer")]);
            InputKey(window, PhysicalKey.ArrowDown);
            Assert.Equal(rows[^2].Sequence, chat.Recalling?.Sequence);
            Assert.Equal("An edit for the old newest prompt", editor.Text);
            InputKey(window, PhysicalKey.ArrowDown);
            Assert.Equal(incoming[0].Sequence, chat.Recalling?.Sequence);
            Assert.Equal("A later question", editor.Text);
            InputKey(window, PhysicalKey.ArrowDown);
            Assert.Equal("", editor.Text);
            Assert.False(chat.BrowsingInput);
        });

    [AvaloniaFact]
    public Task DesktopInputHistorySkipsCarriersControlsAndSnapshotsAndNeverRestoresSentFiles() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Filtered questions", host.Profile.Root).Id;
            var old = new ChatAttachment("private.md", "text/plain", "b2xk");
            host.Store.AppendBatch(id, [
                new("user", "Please clarify", Attachments: [old]), new("assistant", "I can help."),
                new("user", "", Attachments: [old]), new("user", "  /approve all"),
                new("user", "/retained"), new("user", "/retain-version restore guide"),
                new("user", "Use the planner skill.\n\n---\nname: planner\n---\nprivate guide"),
                new("user", "[Selected skill teach]\nPrivate guide"), new("user", "[ASYNC DELEGATION] Report"),
                new("user", "Tool carrier", ToolCallId: "tool_call"),
                new("user", "Open @file:notes.md" + AttachedContext.Marker + "hidden excerpt"),
                new("user", "[CONTEXT SUMMARY]: internal"), new("user", new string('w', 16385)),
                new("user", StandingGoalPrompt.Wakeup + "2]"), new("user", "An invisible\u202e instruction"),
                new("user", "[IMPORTANT: Shell hook wake. hidden]"), new("user", "api_key = sensitive-example"),
                new("assistant", "Visible assistant reply")
            ]);
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            var editor = window.Chat.Composer;
            var pending = new ChatAttachment("draft.md", "text/plain", "bmV3");
            chat.Files.Add(pending);
            chat.Draft = "Keep this draft";
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("Please clarify", editor.Text);
            Assert.Same(pending, Assert.Single(chat.Files));
            editor.Text = "What does @file:missing.md mean here?";
            await window.SendAsync();
            Assert.Null(chat.Warning);
            var submitted = host.Store.LatestUserMessage(id)!;
            Assert.Equal("What does @file:missing.md mean here?", submitted.Content);
            Assert.Empty(submitted.Attachments ?? []);
            Assert.False(chat.BrowsingInput);
            Assert.Same(pending, Assert.Single(chat.Files));
            Assert.Equal("Keep this draft", editor.Text);
            Assert.Equal(editor.Text, host.Store.Get(id)!.Draft);
            Assert.Empty(window.OwnedWindows);
            chat.Files.Clear();
        });

    [AvaloniaTheory]
    [InlineData("/retained")]
    [InlineData("/retain-version restore guide")]
    [InlineData("/new A surprise")]
    public Task DesktopInputHistoryDoesNotReinterpretAnEditAsACommandOrBusyInput(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Reader").Id;
            host.Store.AppendBatch(id, [new("user", "A question"), new("assistant", "A reply")]);
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            InputKey(window, PhysicalKey.ArrowUp);
            window.Chat.Composer.Text = command;
            Assert.False(window.Chat.Completions.IsOpen);
            await Assert.ThrowsAsync<InvalidOperationException>(window.SendAsync);
            Assert.Equal(id, window.CurrentChat.Id);
            Assert.Single(host.Store.List());
            Assert.Equal(command, chat.EditorText);
            InputKey(window, PhysicalKey.Escape);
            InputKey(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal("", window.Chat.Composer.Text);
            Assert.Equal("", chat.Draft);
            chat.Busy = true;
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.False(chat.BrowsingInput);
            chat.Busy = false;
            chat.WorkingElsewhere = true;
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.False(chat.BrowsingInput);
            chat.WorkingElsewhere = false;
            Assert.Equal(2, host.Store.Messages(id).Count);
        });

    [AvaloniaFact]
    public Task DesktopInputHistoryNeverOverwritesACompetingDraftOrLosesStagedFiles() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Shared desktop").Id;
            host.Store.AppendBatch(id, [new("user", "First prompt"), new("assistant", "Reply")]);
            host.Store.SaveDraft(id, "Unsent draft");
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            var pending = new ChatAttachment("pending.md", "text/plain", "b2xk");
            chat.Files.Add(pending);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            window.Chat.Composer.Text = "An edited recall";
            host.Store.SaveDraft(id, "The other window's new text");
            await window.SendAsync();
            Assert.True(chat.DraftConflict);
            Assert.True(chat.BrowsingInput);
            Assert.Equal("An edited recall", chat.EditorText);
            Assert.Equal("Unsent draft", chat.Draft);
            Assert.Equal("The other window's new text", host.Store.Get(id)!.Draft);
            Assert.Equal(2, host.Store.Messages(id).Count);
            Click(window.Chat.CompareDrafts);
            var dialog = await ModalAsync(window);
            Assert.False(chat.BrowsingInput);
            Click(dialog.Accept);
            await UntilAsync(() => !chat.DraftConflict, "The private draft remained in conflict.");
            Assert.Equal("Unsent draft", host.Store.Get(id)!.Draft);
            Assert.Same(pending, Assert.Single(chat.Files));
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("An edited recall", chat.EditorText);
            InputKey(window, PhysicalKey.Escape);
            chat.Files.Clear();
        });

    [AvaloniaFact]
    public Task DesktopInputHistoryKeepsRewindOnTheNewBranchAndItsOwnRowsOnly() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Parent chat").Id;
            var saved = host.Store.AppendBatch(id, [
                new("user", "First question"), new("assistant", "First answer"),
                new("user", "Follow-up"), new("assistant", "Follow-up answer")
            ]);
            await window.OpenAsync(id);
            var source = window.CurrentChat;
            source.Draft = "Parent draft";
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            InputKey(window, PhysicalKey.ArrowUp);
            window.Chat.Composer.Text = "Edited only in the parent";
            InputKey(window, PhysicalKey.Escape);
            await window.RewindAsync(source, new(-1, false));
            var child = window.CurrentChat;
            Assert.NotEqual(id, child.Id);
            Assert.Equal("Follow-up", child.Draft);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("First question", window.Chat.Composer.Text);
            Assert.NotEqual(saved[0].Sequence, child.Recalling?.Sequence);
            Assert.Equal(child.Id, child.Recalling?.SessionId);
            InputKey(window, PhysicalKey.ArrowDown);
            Assert.Equal("Follow-up", window.Chat.Composer.Text);
            Assert.Equal("Parent draft", host.Store.Get(id)!.Draft);
            Assert.Equal(2, host.Store.Messages(child.Id!).Count);
        });

    [AvaloniaFact]
    public Task DesktopInputHistoryLeavesMultilineNavigationAndSelectionAlone() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Multiline").Id;
            host.Store.AppendBatch(id, [new("user", "First"), new("user", "Line one\nLine two"), new("assistant", "Reply")]);
            await window.OpenAsync(id);
            var editor = window.Chat.Composer;
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("Line one\nLine two", editor.Text);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("Line one\nLine two", editor.Text);
            editor.SelectAll();
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("Line one\nLine two", editor.Text);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("First", editor.Text);
            InputKey(window, PhysicalKey.ArrowDown, RawInputModifiers.Alt);
            Assert.Equal("Line one\nLine two", editor.Text);
            InputKey(window, PhysicalKey.Escape);
            Assert.Equal("", editor.Text);
        });

    [AvaloniaFact]
    public Task DesktopInputHistoryKeepsTheSavedDraftSeparateAcrossChatSwitches() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("First").Id;
            var second = host.CreateChat("Second").Id;
            host.Store.AppendBatch(id, [new("user", "First prompt"), new("assistant", "Reply")]);
            host.Store.AppendBatch(second, [new("user", "Second prompt"), new("assistant", "Reply")]);
            await window.OpenAsync(id);
            window.CurrentChat.Draft = "Still writing";
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            window.Chat.Composer.Text = "An unsent first-chat edit";
            await window.OpenAsync(second);
            Assert.Equal("Still writing", host.Store.Get(id)!.Draft);
            InputKey(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal("", window.Chat.Composer.Text);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("Second prompt", window.Chat.Composer.Text);
            InputKey(window, PhysicalKey.Escape);
            await window.OpenAsync(id);
            Assert.Equal("Still writing", window.Chat.Composer.Text);
            Assert.False(window.CurrentChat.BrowsingInput);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("An unsent first-chat edit", window.Chat.Composer.Text);
            InputKey(window, PhysicalKey.Escape);
            await window.CloseCurrentTabAsync();
            Assert.Equal(second, window.CurrentChat.Id);
            await window.ReopenClosedTabAsync();
            Assert.Equal(id, window.CurrentChat.Id);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("An unsent first-chat edit", window.Chat.Composer.Text);
            Assert.Equal("Still writing", host.Store.Get(id)!.Draft);
        });

    [AvaloniaFact]
    public Task DesktopInputHistoryKeepsEditsAcrossSplitArchiveAndConcurrentReplies() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var first = host.CreateInteractiveChat("First");
            var second = host.CreateInteractiveChat("Second");
            host.Store.AppendBatch(first.Id, [new("user", "Same text"), new("assistant", "Answer")]);
            host.Store.AppendBatch(second.Id, [new("user", "Same text"), new("assistant", "Answer")]);
            await window.OpenAsync(first.Id);
            window.CurrentChat.Draft = "Continue this later";
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            window.Chat.Composer.Text = "First chat only";
            await window.SplitAsync(second.Id);
            Assert.Equal(second.Id, window.CurrentChat.Id);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("Same text", window.Chat.Composer.Text);
            InputKey(window, PhysicalKey.Escape);
            await window.SplitAsync();
            await window.ArchiveForUndoAsync(host.Sessions.Capture(first.Id));
            Assert.True(host.Store.Get(first.Id)!.Archived);
            await window.UndoLastArchiveAsync();
            using (var peer = new Hermes.Application.AgentHost(host.Profile))
                peer.Store.AppendBatch(first.Id, [new("user", "Same text"), new("assistant", "Later reply")]);
            await window.OpenAsync(first.Id);
            Assert.Equal("Continue this later", window.Chat.Composer.Text);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("Same text", window.Chat.Composer.Text);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("First chat only", window.Chat.Composer.Text);
            await window.SendAsync();
            Assert.Equal("Continue this later", window.Chat.Composer.Text);
            Assert.Empty(window.CurrentChat.HistoryEdits);
            Assert.Equal("First chat only", host.Store.Messages(first.Id).Last(m => m.Role == "user").Content);
            Assert.Equal("Same text", host.Store.Messages(second.Id).Single(m => m.Role == "user").Content);
        });

    [AvaloniaFact]
    public Task DesktopInputHistoryApprovedProfileChangeDropsOnlyTemporaryRecallEdits() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("First").Id;
            host.Store.AppendBatch(id, [new("user", "First prompt"), new("assistant", "Reply")]);
            await window.OpenAsync(id);
            window.CurrentChat.Draft = "Permanent draft";
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            window.Chat.Composer.Text = "Only in this window";
            var change = window.SwitchProfileAsync("second");
            Click((await ModalAsync(window)).Accept);
            await change.WaitAsync(Token);
            Assert.Equal("second", window.Host.Profile.Name);
            await window.SwitchProfileAsync("default");
            await window.OpenAsync(id);
            Assert.Equal("Permanent draft", window.Chat.Composer.Text);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.Equal("First prompt", window.Chat.Composer.Text);
            Assert.Empty(window.CurrentChat.HistoryEdits);
        });

    [AvaloniaFact]
    public Task DesktopInputHistoryRequiresAnExplicitDecisionBeforeLosingBankedEdits() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("First").Id;
            host.Store.AppendBatch(id, [new("user", "First prompt"), new("assistant", "Reply")]);
            await window.OpenAsync(id);
            InputKey(window, PhysicalKey.ArrowUp);
            window.Chat.Composer.Text = "Keep until I leave";
            InputKey(window, PhysicalKey.Escape);
            window.Close();
            var review = await ModalAsync(window);
            Assert.Equal("Discard history edits", review.Accept.Content);
            var preview = Assert.Single(review.Form.Children.OfType<Expander>());
            Assert.False(preview.IsExpanded);
            var text = Assert.Single(Assert.IsType<StackPanel>(preview.Content).Children.OfType<TextBox>());
            Assert.True(text.IsReadOnly);
            Assert.Equal("Keep until I leave", text.Text);
            Click(review.Cancel);
            await UntilAsync(() => !review.IsVisible, "The review remained open.");
            Assert.True(window.IsVisible);
            var switchProfile = window.SwitchProfileAsync("second");
            review = await ModalAsync(window);
            Click(review.Cancel);
            await switchProfile.WaitAsync(Token);
            Assert.Same(host, window.Host);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("Keep until I leave", window.Chat.Composer.Text);
            window.Chat.Composer.Text = "";
            InputKey(window, PhysicalKey.Escape);
            InputKey(window, PhysicalKey.ArrowUp);
            Assert.Equal("First prompt", window.Chat.Composer.Text);
            Assert.Equal(2, host.Store.Messages(id).Count);
            Assert.Equal("", host.Store.Get(id)!.Draft);
        });
}
