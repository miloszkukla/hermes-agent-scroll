using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static string ImageCommandWorkspace(MainWindow window)
    {
        var path = Directory.CreateDirectory(Path.Combine(window.Host.Profile.Root, "pictures")).FullName;
        File.WriteAllBytes(Path.Combine(path, "small card.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        return path;
    }

    [AvaloniaTheory]
    [InlineData("/image \"small card.png\"")]
    [InlineData("/IMAGE 'small card.png'")]
    [InlineData(@"/image small\ card.png")]
    public Task DesktopImageCommandKeepsTheCaptionAndAddsAPreviewableFileWithoutSending(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Workspace = ImageCommandWorkspace(window);
            chat.SavedText = "Existing caption";
            chat.Draft = command;
            chat.Files.Add(DraftImage);
            await window.SendAsync();
            Assert.True(chat.IsNotice, chat.Warning);
            Assert.Contains("small card.png", chat.Warning);
            Assert.Contains("1 × 1", chat.Warning);
            Assert.Equal("Existing caption", chat.Draft);
            Assert.Equal(2, chat.Files.Count);
            Assert.Same(DraftImage, chat.Files[0]);
            var picture = chat.Files[1];
            Assert.Equal("small card.png", picture.Name);
            Assert.Equal("image/png", picture.MediaType);
            Assert.Null(chat.Id);
            Assert.Empty(chat.Items);
            var preview = window.PreviewAttachmentAsync(picture);
            var sheet = await ModalAsync(window);
            Assert.Contains(sheet.Form.Children.OfType<Image>(), image => image.Source != null);
            Click(sheet.Cancel);
            await preview;
            Assert.Null(chat.Id);
            chat.Files.Clear();
            chat.SavedText = null;
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("/image")]
    [InlineData("/image 'small card.png' caption")]
    [InlineData("/image ../outside.png")]
    [InlineData("/image https://private.invalid/image.png")]
    [InlineData("/image 'small card.png'\ncontinue")]
    [InlineData("/q /image 'small card.png'")]
    [InlineData("/queue edit 1 /IMAGE 'small card.png'")]
    [InlineData("/s /image 'small card.png'")]
    public Task DesktopImageCommandRefusesMalformedOrQueuedInputWithoutTouchingTheDraft(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Workspace = ImageCommandWorkspace(window);
            chat.Files.Add(DraftImage);
            chat.Draft = command;
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Null(chat.Id);
            Assert.Empty(chat.Items);
            chat.Files.Clear();
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("busy")]
    [InlineData("elsewhere")]
    [InlineData("conflict")]
    [InlineData("restored")]
    [InlineData("missing workspace")]
    [InlineData("full")]
    public Task DesktopImageCommandRequiresTheCurrentIdlePrivateDraft(string state) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            var workspace = ImageCommandWorkspace(window);
            const string command = "/image 'small card.png'";
            chat.Workspace = state == "missing workspace" ? null : workspace;
            chat.Busy = state == "busy";
            chat.WorkingElsewhere = state == "elsewhere";
            chat.DraftConflict = state == "conflict";
            if (state == "restored") chat.SavedText = command;
            if (state == "full")
                for (int i = 0; i < Attachments.Limit; i++) chat.Files.Add(DraftImage);
            chat.Draft = command;
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Equal(command, chat.Draft);
            Assert.Equal(state == "full" ? Attachments.Limit : 0, chat.Files.Count);
            Assert.Null(chat.Id);
            Assert.Empty(chat.LocalQueue);
            chat.Busy = false;
            chat.WorkingElsewhere = false;
            chat.DraftConflict = false;
            chat.Files.Clear();
            chat.SavedText = null;
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task DesktopImageCommandDoesNotReplayRestoredDraftsSavedPromptsOrOldQueuedCommands() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateInteractiveChat(workspace: ImageCommandWorkspace(window)).Id;
            const string command = "/image 'small card.png'";
            host.Store.Append(id, new("user", command));
            host.Store.SaveDraft(id, command);
            host.Store.EnqueueInput(id, command, []);
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            Assert.Equal(command, chat.Draft);
            await window.SendAsync();
            Assert.Contains("restored", chat.Warning);
            Assert.Empty(chat.Files);
            chat.Draft = "/retry";
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            Assert.Equal(id, chat.Id);
            chat.Draft = "/q drain";
            var draining = window.SendAsync();
            var sheet = await ModalAsync(window);
            Assert.Equal("Resume queue", sheet.Accept.Content);
            Click(sheet.Accept);
            await draining.WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Contains("idle private chat", chat.Warning);
            Assert.Empty(chat.Files);
            Assert.Single(host.Store.Messages(id));
            Assert.Equal(command, Assert.Single(host.Store.QueuedInputs(id)).Text);
            Assert.Null(chat.QueuePermit);
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task DesktopImageCommandConnectedClientNeverOpensTheLocalFile() =>
        WithGatewayWindowAsync(false, async (window, _, _, _) =>
        {
            var chat = window.CurrentChat;
            chat.Workspace = ImageCommandWorkspace(window);
            chat.Draft = "/image 'small card.png'";
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            Assert.Equal("/image 'small card.png'", chat.Draft);
            Assert.Empty(chat.Files);
            Assert.Null(chat.Id);
            chat.Draft = "";
        });
}
