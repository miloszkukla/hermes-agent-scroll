using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("/compose", "/pause stop everything")]
    [InlineData("/prompt", "/q delete 1")]
    [InlineData("/prompt", "//wrap this")]
    public Task DesktopComposeSendsEditedSlashesAsTextExactlyOnce(string verb, string text) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = verb + " Explain output";
            var start = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Equal("Compose a prompt · Hermes", sheet.Title);
            var editor = Assert.Single(sheet.Form.Children.OfType<TextBox>());
            Assert.Equal("Explain output", editor.Text);
            editor.Text = text + "\nKeep the examples.";
            Click(ButtonNamed(sheet, "Send now"));
            await start;
            Assert.False(window.Host.Pause.IsPaused);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(chat.Draft);
            Assert.Equal(editor.Text, Assert.Single(window.Host.Store.Messages(chat.Id!), m => m.Role == "user").Content);
        });

    [AvaloniaFact]
    public Task DesktopComposeKeyboardKeepsTheOriginalAndEscapesSavedControlText() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Summarize the changes";
            window.KeyPressQwerty(PhysicalKey.E, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.E, RawInputModifiers.Control);
            var sheet = await ModalAsync(window);
            var editor = Assert.Single(sheet.Form.Children.OfType<TextBox>());
            Assert.Equal(chat.Draft, editor.Text);
            editor.Text = "Discard this new paragraph.";
            Click(sheet.Cancel);
            Assert.Equal("Summarize the changes", chat.Draft);
            var reopened = window.ComposeAsync(chat);
            sheet = await ModalAsync(window);
            editor = Assert.Single(sheet.Form.Children.OfType<TextBox>());
            editor.Text = "/review Compare warm and cold starts\n\nCover these clients\n- Terminal\n- Desktop";
            Frame(sheet, "compose-prompt");
            Click(sheet.Accept);
            await reopened;
            Assert.Equal("/" + editor.Text, chat.Draft);
            Assert.Equal(chat.Draft, window.Host.Profile.ReadDraft());
            Assert.Null(chat.Id);
            var edit = window.ComposeAsync(chat);
            var again = await ModalAsync(window);
            Assert.Equal(editor.Text, Assert.Single(again.Form.Children.OfType<TextBox>()).Text);
            Click(again.Cancel);
            await edit;
            await window.SendAsync();
            Assert.Equal(editor.Text, Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user").Content);
            Assert.Empty(window.Host.Store.SideJobs(chat.Id!));
        });

    [AvaloniaFact]
    public Task DesktopComposeRefusedFilePreviewLeavesEditedDraftAndAttachment() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "/prompt";
            chat.Files.Add(DraftImage);
            var sending = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Single(sheet.Form.Children.OfType<TextBox>()).Text = RefDraft;
            Click(ButtonNamed(sheet, "Send now"));
            var review = await ModalAsync(window);
            Assert.Contains("Approved excerpt", ReviewedText(review));
            Click(review.Cancel);
            await sending;
            Assert.Null(chat.Id);
            Assert.Equal(RefDraft, chat.Draft);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            chat.Files.Clear();
        }, ConfigureReferences);

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopComposeRefusesAnotherClientDraftWithoutSendingOrLosingText(bool useMine) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "First turn";
            await window.SendAsync();
            chat.Draft = "/compose Initial text";
            var pending = window.SendAsync();
            var sheet = await ModalAsync(window);
            var editor = Assert.Single(sheet.Form.Children.OfType<TextBox>());
            editor.Text = "New edited draft";
            window.Host.Store.SaveDraft(chat.Id!, "The other client's replacement");
            Click(ButtonNamed(sheet, "Send now"));
            Assert.True(sheet.IsVisible);
            Assert.Contains("changed", sheet.Error.Text);
            Assert.Equal("New edited draft", editor.Text);
            Assert.Equal("/compose Initial text", chat.Draft);
            Assert.Equal("The other client's replacement", window.Host.Store.Get(chat.Id!)!.Draft);
            Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
            Assert.Equal("Compare drafts", sheet.Accept.Content);
            Click(sheet.Accept);
            var choices = await ModalAsync(window);
            Assert.Equal("Compare drafts · Hermes", choices.Title);
            Assert.True(chat.DraftConflict);
            Assert.Equal("New edited draft", chat.Draft);
            Assert.Equal("The other client's replacement", window.Host.Store.Get(chat.Id!)!.Draft);
            Click(useMine ? choices.Accept : ButtonNamed(choices, "Use saved"));
            await pending;
            Assert.False(chat.DraftConflict);
            Assert.Equal(useMine ? "New edited draft" : "The other client's replacement", chat.Draft);
            Assert.Equal(chat.Draft, window.Host.Store.Get(chat.Id!)!.Draft);
            Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
        });

    [AvaloniaFact]
    public Task DesktopComposeWhileBusyOnlyStagesTheResultForTheNextTurn() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Pause during the first turn";
            var sending = window.SendAsync();
            await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await UntilAsync(() => chat.CanSteer, "The parent was not ready.");
            chat.Draft = "/compose Future request";
            var edit = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.DoesNotContain(sheet.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Send now");
            Click(sheet.Accept);
            await edit;
            provider.Finish.TrySetResult();
            await sending;
            Assert.Equal("Future request", chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Single(window.Host.Store.Messages(chat.Id!), row => row.Role == "user");
        });
}
