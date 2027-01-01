using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Desktop.Views;
using Hermes.Storage;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task TwoWindowsCannotOverwriteOneAnothersDraftOrCloseWithUnresolvedText() =>
        WithWindowAsync(async (first, _) =>
        {
            var id = first.Host.CreateChat("Shared editor").Id;
            first.Host.Store.SaveDraft(id, "Starting point");
            await first.OpenAsync(id);
            var second = await LaunchDraftWindowAsync(first.Host.Profile);
            try
            {
                if (second.CurrentChat.Id != id) await second.OpenAsync(id);
                var other = second.CurrentChat;
                Assert.Equal("Starting point", other.Draft);
                first.CurrentChat.Draft = "An edit from the first window.";
                await first.FreshAsync();
                other.Draft = "New words from the second window.";
                await UntilAsync(() => other.DraftConflict, "A stale auto-save did not report the collision.");
                Assert.Equal("An edit from the first window.", first.Host.Store.Get(id)!.Draft);
                second.Close();
                await UntilAsync(() => other.Warning?.Contains("Could not save your draft") == true,
                    "Closing the window did not warn about an unsaved draft.");
                Assert.True(second.IsVisible);
                Assert.Equal("New words from the second window.", other.Draft);
                Click(second.Chat.CompareDrafts);
                var dialog = await ModalAsync(second);
                Frame(dialog, "draft-conflict");
                Assert.Equal("Compare drafts · Hermes", dialog.Title);
                first.Host.Store.SaveDraft(id, "A third edit while comparing.");
                Click(dialog.Accept);
                await UntilAsync(() => dialog.Error.IsVisible, "Comparison silently replaced a more recent edit.");
                Assert.Equal("A third edit while comparing.", first.Host.Store.Get(id)!.Draft);
                Click(dialog.Cancel);
                await UntilAsync(() => !dialog.IsVisible, "Dialog did not close.");
                Click(second.Chat.CompareDrafts);
                var fresh = await ModalAsync(second);
                Click(fresh.Actions.Children.OfType<Button>().Single(b => b.Content is "Use saved"));
                await UntilAsync(() => !other.DraftConflict, "Choosing the saved text did not reconcile drafts.");
                Assert.Equal("A third edit while comparing.", other.Draft);
                Assert.Equal(other.Draft, other.SavedText);
                Assert.Empty(first.Host.Store.Messages(id));
            }
            finally
            {
                second.CurrentChat.Draft = first.Host.Store.Get(id)!.Draft;
                second.Close();
                await UntilAsync(() => !second.IsVisible, "The second window did not close.");
            }
        });

    [AvaloniaFact]
    public Task StaleComposerDoesNotSendOrReplaceAnotherDraftWithoutConsent() =>
        WithWindowAsync(async (window, _) =>
        {
            var id = window.Host.CreateChat("Comparison").Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            using var other = new SessionStore(window.Host.Profile.SessionsPath);
            chat.Draft = "Text from this window";
            other.SaveDraft(id, "Written elsewhere");
            await window.SendAsync();
            Assert.True(chat.DraftConflict);
            Assert.Empty(other.Messages(id));
            Assert.Equal("Written elsewhere", other.Get(id)!.Draft);
            chat.Files.Add(DraftImage);
            var comparison = window.CompareDraftsAsync(chat);
            var dialog = await ModalAsync(window);
            Click(dialog.Accept);
            await comparison;
            Assert.Equal("Text from this window", other.Get(id)!.Draft);
            Assert.False(chat.DraftConflict);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            chat.Files.Clear();
            await window.SendAsync();
            Assert.Equal("", other.Get(id)!.Draft);
            Assert.Equal("Text from this window", Assert.Single(other.Messages(id), m => m.Role == "user").Content);
        });

    [AvaloniaFact]
    public Task ASecondWriteDuringAcceptanceIsNeverClearedByTheFirstSender() =>
        WithWindowAsync(async (window, provider) =>
        {
            var id = window.Host.CreateChat("Pending turn").Id;
            await window.OpenAsync(id);
            using var other = new SessionStore(window.Host.Profile.SessionsPath);
            var chat = window.CurrentChat;
            chat.Draft = "Pause to let another client save";
            var sending = window.SendAsync();
            try
            {
                await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                other.SaveDraft(id, "New text from a second editor");
            }
            finally { provider.Finish.TrySetResult(); }
            await sending;
            Assert.Equal("", chat.Draft);
            Assert.Equal("New text from a second editor", other.Get(id)!.Draft);
            await window.FreshAsync();
            await window.OpenAsync(id);
            Assert.Equal("New text from a second editor", window.CurrentChat.Draft);
        });
}
