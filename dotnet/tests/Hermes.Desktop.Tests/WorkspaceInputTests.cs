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
    private static void ConfigureReferences(AgentHost host)
    {
        var folder = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "project"));
        host.Configure(host.Settings with { Workspace = folder.FullName, Vision = true, Model = "local-model" });
        File.WriteAllText(Path.Combine(folder.FullName, "release notes.md"), "Before\nApproved excerpt\nAfter");
    }

    private const string RefDraft = "Explain @file:`release notes.md`:2-2";

    private static string ReviewedText(Sheet sheet)
    {
        Assert.Equal("Review workspace context · Hermes", sheet.Title);
        return sheet.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Single(b => b.Name == "ReferencePreview").Text!;
    }

    [AvaloniaFact]
    public Task DesktopWorkspaceInputDeclineKeepsAnUnsentDraftAndItsAttachments() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = RefDraft;
        chat.Files.Add(DraftImage);
        var pending = window.SendAsync();
        var sheet = await ModalAsync(window);
        Assert.True(chat.Submitting);
        Assert.Equal("Send snapshot", sheet.Accept.Content);
        var preview = ReviewedText(sheet);
        Assert.Contains("Approved excerpt", preview);
        Assert.DoesNotContain("Before", preview);
        Assert.DoesNotContain("After", preview);
        Assert.Contains(chat.Model!, preview);
        Assert.Contains(chat.Workspace!, preview);
        Assert.Empty(window.Host.Store.List());
        await window.SendAsync();
        Frame(sheet, "workspace-preview");
        Click(sheet.Cancel);
        await pending;
        Assert.False(chat.Submitting);
        Assert.Equal(RefDraft, chat.Draft);
        Assert.Equal(DraftImage, Assert.Single(chat.Files));
        Assert.Empty(window.Host.Store.List());
        chat.Files.Clear();
        chat.Draft = "";
    }, ConfigureReferences);

    [AvaloniaFact]
    public Task DesktopWorkspaceInputRetryKeepsApprovedBytesWhileEditUsesTheOriginalReference() => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        var path = Path.Combine(chat.Workspace!, "release notes.md");
        chat.Draft = RefDraft;
        chat.Files.Add(DraftImage);
        var pending = window.SendAsync();
        var sheet = await ModalAsync(window);
        var preview = ReviewedText(sheet);
        File.WriteAllText(path, "Fresh\nNew contents");
        Click(sheet.Accept);
        await pending;
        Assert.Null(chat.Warning);
        var row = Assert.Single(chat.Items, item => item.IsUser);
        Assert.Equal(RefDraft, row.UserText);
        Assert.True(row.HasWorkspaceContext);
        Assert.EndsWith(row.Source.Content, preview);
        Assert.DoesNotContain("New contents", row.Text);
        Assert.Equal(RefDraft, chat.Title);
        row.Expanded = true;
        Assert.Contains("Approved excerpt", row.UserText);
        row.Expanded = false;
        Frame(window, "workspace-result");
        File.Delete(path);
        chat.Draft = "/retry";
        pending = window.SendAsync();
        sheet = await ModalAsync(window);
        Assert.Equal("Retry in branch", sheet.Accept.Content);
        Assert.EndsWith(row.Source.Content, ReviewedText(sheet));
        Click(sheet.Cancel);
        await pending;
        Assert.Single(window.Host.Store.List());
        Assert.Same(chat, window.CurrentChat);
        chat.Draft = "/retry";
        pending = window.SendAsync();
        sheet = await ModalAsync(window);
        Click(sheet.Accept);
        await pending;
        var branch = window.CurrentChat;
        Assert.Null(branch.Warning);
        Assert.NotEqual(chat.Id, branch.Id);
        var copy = Assert.Single(branch.Items, item => item.IsUser);
        Assert.Equal(row.Text, copy.Text);
        Assert.Equal(DraftImage, Assert.Single(copy.Source.Attachments!));
        await window.BranchAsync(copy.Source, true);
        Assert.Equal(RefDraft, window.CurrentChat.Draft);
        Assert.Single(window.CurrentChat.Files);
        window.CurrentChat.Files.Clear();
        window.CurrentChat.Draft = "";
    }, ConfigureReferences);

    [AvaloniaFact]
    public Task DesktopWorkspaceInputCompletionQuotesSpacesAndKeepsTheLineRangeAndRemainder() =>
        WithWindowAsync(async (window, _) =>
        {
            var composer = window.Chat.Composer;
            composer.Focus();
            window.KeyTextInput("Read @file:rel:2-2 and compare.");
            composer.CaretIndex = "Read @file:rel".Length;
            await UntilAsync(() => window.Chat.Completions.IsOpen, "No local reference suggestions appeared.");
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.Equal(RefDraft.Replace("Explain", "Read") + " and compare.", window.CurrentChat.Draft);
            Assert.Equal(composer.Text!.IndexOf(":2-2", StringComparison.Ordinal), composer.CaretIndex);
            Assert.False(window.Chat.Completions.IsOpen);
            Assert.Empty(window.Host.Store.List());
            window.CurrentChat.Draft = "";
        }, ConfigureReferences);

    [AvaloniaFact]
    public Task DesktopWorkspaceInputQueueWaitsForApprovalAndSendsOnlyFrozenText() => WithWindowAsync(async (window, provider) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = "Pause here";
        var first = window.SendAsync();
        await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await UntilAsync(() => chat.CanSteer, "The first turn has not committed.");
        chat.Files.Add(DraftImage);
        chat.Draft = RefDraft;
        var queue = window.QueueLocalDraftAsync(chat);
        var sheet = await ModalAsync(window);
        Assert.Equal("Queue snapshot", sheet.Accept.Content);
        Click(sheet.Cancel);
        await queue;
        Assert.Equal(RefDraft, chat.Draft);
        Assert.Single(chat.Files);
        Assert.Empty(chat.LocalQueue);
        queue = window.QueueLocalDraftAsync(chat);
        sheet = await ModalAsync(window);
        var preview = ReviewedText(sheet);
        provider.Finish.TrySetResult();
        await UntilAsync(() => chat.Items.Any(m => m.Text == "Finished"), "The active turn did not finish during approval.");
        Assert.False(first.IsCompleted);
        File.Delete(Path.Combine(chat.Workspace!, "release notes.md"));
        Click(sheet.Accept);
        await queue;
        await first;
        Assert.Null(chat.Warning);
        Assert.Empty(chat.LocalQueue);
        Assert.Empty(chat.Files);
        Assert.Empty(chat.Draft);
        var sent = chat.Items.Last(m => m.IsUser);
        Assert.EndsWith(sent.Text, preview);
        Assert.Equal(DraftImage, Assert.Single(sent.Source.Attachments!));
    }, ConfigureReferences);

    [AvaloniaFact]
    public Task DesktopWorkspaceInputQueueEditRequiresAChangedPreviewAndANewItemId() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var id = host.CreateChat(workspace: host.Settings.Workspace).Id;
        var original = await host.PreviewWorkspaceReferencesAsync(id, RefDraft, token: Token);
        var item = host.Store.EnqueueInput(id, original!.Expanded, [], "");
        await window.OpenAsync(id);
        var chat = window.CurrentChat;
        var current = window.ReviewLocalQueueAsync(chat);
        var queue = await ModalAsync(window);
        Click(ButtonNamed(queue, "Edit"));
        var editor = await ChildEditorAsync(queue, "Edit queued message");
        Assert.Equal(RefDraft, Assert.Single(editor.Form.Children.OfType<TextBox>()).Text);
        File.WriteAllText(Path.Combine(chat.Workspace!, "release notes.md"), "Header\nUpdated excerpt");
        Click(editor.Accept);
        var review = await ChildEditorAsync(editor, "Review workspace context");
        Assert.Contains("Updated excerpt", ReviewedText(review));
        Click(review.Cancel);
        await UntilAsync(() => editor.Error.IsVisible, "Canceling must keep the queue editor open.");
        Assert.Equal(item.Id, Assert.Single(host.Store.QueuedInputs(id)).Id);
        Click(editor.Accept);
        review = await ChildEditorAsync(editor, "Review workspace context");
        Click(review.Accept);
        await UntilAsync(() => !queue.IsVisible, "The previous queue review did not close.");
        queue = await ModalAsync(window);
        var updated = Assert.Single(host.Store.QueuedInputs(id));
        Assert.NotEqual(item.Id, updated.Id);
        Assert.Contains("Updated excerpt", updated.Text);
        Assert.DoesNotContain("Approved excerpt", updated.Text);
        File.Delete(Path.Combine(chat.Workspace!, "release notes.md"));
        Click(queue.Accept);
        await current;
        Assert.Null(chat.Warning);
        Assert.Equal(updated.Text, Assert.Single(chat.Items, i => i.IsUser).Text);
    }, ConfigureReferences);
}
