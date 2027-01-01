using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Desktop.Views;
using Hermes.Runtime;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<ChatItem> QuoteSourceAsync(MainWindow window)
    {
        var host = window.Host;
        var id = host.CreateInteractiveChat("Release checks").Id;
        host.Store.AppendBatch(id, [
            new("user", "What remains to ship?"),
            new("assistant", "Run the checks.\nThen publish the Linux build and share the report.")
        ]);
        await window.OpenAsync(id);
        var source = window.CurrentChat.Items.Last();
        Assert.True(source.CanReply);
        return source;
    }

    private static async Task SelectQuoteAsync(MainWindow window, ChatItem item, string? text = null)
    {
        var select = window.ChooseReplyAsync(window.CurrentChat, item);
        var sheet = await ModalAsync(window);
        Assert.Equal("Quote a message · Hermes", sheet.Title);
        if (text != null)
        {
            var editor = Assert.Single(sheet.Form.Children.OfType<StackPanel>().SelectMany(s => s.Children.OfType<TextBox>()));
            Assert.True(editor.IsReadOnly);
            var position = item.Source.Content.IndexOf(text, StringComparison.Ordinal);
            Assert.True(position >= 0);
            editor.SelectionStart = position;
            editor.SelectionEnd = position + text.Length;
            Assert.Equal(text, editor.SelectedText);
            Frame(sheet, "quote-selection");
        }
        Click(sheet.Accept);
        await UntilAsync(() => select.IsCompleted || sheet.Error.IsVisible, "The quotation did not close.");
        Assert.False(sheet.Error.IsVisible, sheet.Error.Text);
        await select.WaitAsync(Token);
        Assert.True(window.CurrentChat.HasReplyTarget);
    }

    [AvaloniaFact]
    public Task DesktopQuoteClickAndKeyboardFocusPreserveOnlyTheHighlightedWords() =>
        WithWindowAsync(async (window, _) =>
        {
            var source = await QuoteSourceAsync(window);
            foreach (var pointer in new[] { true, false })
            {
                var select = window.ChooseReplyAsync(window.CurrentChat, source);
                var sheet = await ModalAsync(window);
                var editor = Assert.Single(sheet.Form.Children.OfType<StackPanel>().SelectMany(s => s.Children.OfType<TextBox>()));
                Assert.True(editor.Focus());
                const string words = "Linux build";
                editor.SelectionStart = source.Source.Content.IndexOf(words, StringComparison.Ordinal);
                editor.SelectionEnd = editor.SelectionStart + words.Length;
                Assert.Equal(words, editor.SelectedText);
                sheet.UpdateLayout();
                if (pointer)
                {
                    var point = sheet.Accept.TranslatePoint(new Point(8, 8), sheet)!.Value;
                    sheet.MouseDown(point, MouseButton.Left);
                    sheet.MouseUp(point, MouseButton.Left);
                }
                else
                {
                    Assert.True(sheet.Accept.Focus());
                    sheet.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "Enter");
                    if (sheet.IsVisible) sheet.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "Enter");
                }
                await UntilAsync(() => select.IsCompleted || sheet.Error.IsVisible, "The quotation did not close.");
                Assert.False(sheet.Error.IsVisible, sheet.Error.Text);
                await select.WaitAsync(Token);
                Assert.Equal(words, window.CurrentChat.ReplyExcerpt);
            }
        });

    [AvaloniaFact]
    public Task DesktopQuoteAppliesOnlyToOneTurnAndRestoresASeparateHeader() =>
        WithWindowAsync(async (window, provider) =>
        {
            var source = await QuoteSourceAsync(window);
            var chat = window.CurrentChat;
            var id = chat.Id!;
            var host = window.Host;
            chat.Draft = "  Which checks are required?  ";
            var userText = chat.Draft;
            await SelectQuoteAsync(window, source, "checks.\nThen publish");
            Assert.Equal("checks. Then publish", chat.ReplyExcerpt);
            Assert.Equal(userText, chat.Draft);
            Assert.True(window.Chat.ReplyPreview.IsEffectivelyVisible);
            Frame(window, "quote-composer");
            var requests = new List<ChatMessage[]>();
            provider.ObserveInput = (messages, _) =>
            {
                requests.Add(messages.ToArray());
                return Task.CompletedTask;
            };
            await window.SendAsync();
            Assert.Null(chat.Warning);
            Assert.Null(chat.ReplyTarget);
            Assert.Equal("", chat.Draft);
            var input = Assert.Single(requests).Last();
            Assert.Equal("user", input.Role);
            Assert.Contains("[Reply context]", input.Content);
            Assert.Contains("> checks. Then publish", input.Content);
            Assert.EndsWith(userText, input.Content);
            var row = chat.Items.Last(m => m.IsUser);
            Assert.Equal(userText, row.Text);
            Assert.Equal("Hermes  ·  checks. Then publish", row.ReplyText);
            Assert.Equal(source.Source.Sequence, row.Reply!.SourceSequence);
            var persisted = host.Store.Messages(id);
            Assert.Equal(userText, persisted.Last(m => m.Role == "user").Content);
            Assert.DoesNotContain(persisted, m => m.Content.Contains("[Reply context]"));
            await window.OpenAsync(id);
            var reopened = window.CurrentChat;
            Assert.NotSame(chat, reopened);
            Assert.Null(reopened.ReplyTarget);
            Assert.Equal(row.Reply, reopened.Items.Last(m => m.IsUser).Reply);
            Frame(window, "quote-response");
            reopened.Draft = "A later question";
            await window.SendAsync();
            Assert.Equal(2, requests.Count);
            Assert.DoesNotContain(requests[1], m => m.Content.Contains("[Reply context]"));
            Assert.Null(reopened.Items.Last(m => m.IsUser).Reply);
        });

    [AvaloniaFact]
    public Task DesktopQuoteRemainsLocalUntilCommittedAndDisablesBusyInput() =>
        WithWindowAsync(async (window, provider) =>
        {
            var source = await QuoteSourceAsync(window);
            var chat = window.CurrentChat;
            var id = chat.Id!;
            chat.Draft = "Please explain";
            await SelectQuoteAsync(window, chat.Items.First());
            Assert.Equal("Replying to yourself", chat.ReplyHeading);
            var target = chat.ReplyTarget;
            var another = window.Host.CreateInteractiveChat("Other");
            await window.OpenAsync(another.Id);
            Assert.Null(window.CurrentChat.ReplyTarget);
            await window.OpenAsync(id);
            Assert.Same(chat, window.CurrentChat);
            Assert.Same(target, chat.ReplyTarget);
            InputKey(window, PhysicalKey.ArrowUp, RawInputModifiers.Alt);
            Assert.False(chat.BrowsingInput);
            Assert.Equal("Please explain", chat.Draft);
            provider.ObserveInput = async (rows, token) =>
            {
                Assert.Contains("their own earlier message", rows.Last().Content);
                provider.Streaming.TrySetResult();
                await provider.Finish.Task.WaitAsync(token);
            };
            var send = window.SendAsync();
            try
            {
                await UntilAsync(() => provider.Streaming.Task.IsCompleted && !chat.HasReplyTarget || send.IsCompleted, "No admission.");
                Assert.False(send.IsCompleted, chat.Warning);
                Assert.True(chat.Busy);
                Assert.False(chat.CanSteer);
                Assert.Null(chat.BusyInput);
                chat.Draft = "Do not queue this";
                await window.QueueLocalDraftAsync(chat);
                Assert.Empty(window.Host.Store.QueuedInputs(id));
                await Assert.ThrowsAsync<InvalidOperationException>(() => window.ChooseReplyAsync(chat, source));
            }
            finally
            {
                provider.Finish.TrySetResult();
                await send.WaitAsync(Token);
            }
            Assert.False(chat.HasReplyTarget);
            Assert.Equal("Do not queue this", chat.Draft);
            Assert.Equal("You  ·  What remains to ship?", chat.Items.Last(m => m.IsUser).ReplyText);
        });

    [AvaloniaTheory]
    [InlineData("/q enqueue this")]
    [InlineData("/new")]
    [InlineData("/busy interrupt")]
    [InlineData("/retained")]
    [InlineData("/s another")]
    [InlineData("@file:private.md")]
    public Task DesktopQuoteNeverBecomesAControlOrExpansion(string input) =>
        WithWindowAsync(async (window, _) =>
        {
            var item = await QuoteSourceAsync(window);
            var chat = window.CurrentChat;
            await SelectQuoteAsync(window, item);
            var target = chat.ReplyTarget;
            chat.Draft = input;
            await window.SendAsync();
            Assert.Same(chat, window.CurrentChat);
            Assert.Same(target, chat.ReplyTarget);
            Assert.Equal(input, chat.Draft);
            Assert.Contains("Remove the quote", chat.Warning);
            Assert.Equal(2, window.Host.Store.Messages(chat.Id!).Count);
            Assert.Empty(window.Host.Store.QueuedInputs(chat.Id!));
            Click(window.Chat.CancelReplyButton);
            Assert.Null(chat.ReplyTarget);
            Assert.Equal(input, chat.Draft);
        });

    [AvaloniaTheory]
    [InlineData("owner")]
    [InlineData("history")]
    [InlineData("file")]
    public Task DesktopQuoteRefusesContextChangesAndPreservesUnsentText(string change) =>
        WithWindowAsync(async (window, _) =>
        {
            var item = await QuoteSourceAsync(window);
            var chat = window.CurrentChat;
            var host = window.Host;
            await SelectQuoteAsync(window, item);
            var target = chat.ReplyTarget;
            chat.Draft = "My reply";
            if (change == "owner")
                host.Configure(host.Settings with { BaseUrl = "https://provider.example/v1", Protocol = ProviderKind.Responses });
            else if (change == "history") host.Store.AppendBatch(chat.Id!, [new("user", "Another turn"), new("assistant", "Answer")]);
            else chat.Files.Add(new ChatAttachment("notes.md", "text/plain", "YWJj"));
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Same(target, chat.ReplyTarget);
            Assert.Equal("My reply", chat.Draft);
            Assert.DoesNotContain(host.Store.Messages(chat.Id!), m => m.Content.Contains("My reply"));
            chat.Files.Clear();
            Click(window.Chat.CancelReplyButton);
        });

    [AvaloniaFact]
    public Task DesktopQuoteSelectionCannotReviveADismissedOrChangedConversation() =>
        WithWindowAsync(async (window, _) =>
        {
            var item = await QuoteSourceAsync(window);
            var chat = window.CurrentChat;
            chat.Draft = "Existing draft";
            var select = window.ChooseReplyAsync(chat, item);
            var sheet = await ModalAsync(window);
            chat.Draft = "Changed before approval";
            Click(sheet.Accept);
            await UntilAsync(() => sheet.Error.IsVisible, "A stale draft was accepted.");
            Click(sheet.Cancel);
            await select.WaitAsync(Token);
            Assert.Null(chat.ReplyTarget);
            Assert.Equal("Changed before approval", chat.Draft);
            await SelectQuoteAsync(window, item);
            await window.CloseCurrentTabAsync();
            await window.ReopenClosedTabAsync();
            Assert.Equal("Changed before approval", window.CurrentChat.Draft);
            Assert.Null(window.CurrentChat.ReplyTarget);
        });

    [AvaloniaFact]
    public Task DesktopQuoteNavigatesToTheOriginalAcrossPagesAfterReopening() =>
        WithWindowAsync(async (window, _) =>
        {
            var source = await QuoteSourceAsync(window);
            var id = window.CurrentChat.Id!;
            window.Host.Store.AppendBatch(id, Enumerable.Range(1, 44).SelectMany(i => new ChatMessage[]
                { new("user", $"Question {i}"), new("assistant", $"Answer {i}") }).ToArray());
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            Assert.DoesNotContain(chat.Items, m => m.Source.Sequence == source.Source.Sequence);
            await window.ReadHistoryAsync(chat);
            var earlier = chat.DisplayedItems.Single(m => m.Source.Sequence == source.Source.Sequence);
            await SelectQuoteAsync(window, earlier);
            chat.Draft = "Continue from there";
            await window.SendAsync();
            Assert.Null(chat.Warning);
            await window.OpenAsync(id);
            var reopened = window.CurrentChat;
            Assert.DoesNotContain(reopened.Items, m => m.Source.Sequence == source.Source.Sequence);
            var reply = reopened.Items.Last(m => m.IsUser);
            Assert.Equal(earlier.Source.Sequence, reply.Reply!.SourceSequence);
            await UntilAsync(() =>
            {
                window.UpdateLayout();
                return window.Chat.Transcript.GetVisualDescendants().OfType<Button>().Any(b =>
                    b.DataContext == reply && AutomationProperties.GetName(b) == "Go to quoted message" && b.IsEffectivelyVisible);
            }, "The reply did not render.");
            var link = window.Chat.Transcript.GetVisualDescendants().OfType<Button>().Single(b =>
                b.DataContext == reply && AutomationProperties.GetName(b) == "Go to quoted message" && b.IsEffectivelyVisible);
            Click(link);
            await UntilAsync(() => reopened.ReadingHistory && !reopened.LoadingHistory, "The earlier page did not open.");
            Assert.Contains(reopened.DisplayedItems, m => m.Source.Sequence == source.Source.Sequence);
            Assert.Null(reopened.ReplyTarget);
        });
}
