using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("/copy", 104)]
    [InlineData("/COPY 1", 1)]
    [InlineData("/copy  32", 32)]
    [InlineData("/copy 104", 104)]
    public Task DesktopClipboardPicksFromTheEntirePrivateConversation(string command, int number) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateInteractiveChat().Id;
            for (int i = 1; i <= 104; i++)
            {
                host.Store.Append(id, new("user", "Private question"));
                host.Store.Append(id, new("assistant", $"Answer {i} · Ελληνικά\n```cs\n1 + 1\n```", Reasoning: "internal only"));
            }
            host.Store.Append(id, new("assistant", "Interrupted", IsError: true));
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            Assert.True(chat.Items.Count < 104);
            var count = chat.Items.Count;
            await window.Clipboard!.SetTextAsync("untouched");
            chat.SavedText = "Keep this draft";
            chat.Draft = command;
            chat.Files.Add(DraftImage);
            await window.SendAsync();
            Assert.Equal($"Answer {number} · Ελληνικά\n```cs\n1 + 1\n```", await window.Clipboard!.TryGetTextAsync());
            Assert.Equal($"Copied response {number}.", chat.Warning);
            Assert.True(chat.IsNotice);
            Assert.Same(DraftImage, Assert.Single(chat.Files));
            Assert.Equal("Keep this draft", chat.Draft);
            Assert.Equal(count, chat.Items.Count);
            Assert.Equal(209, host.Store.Messages(id).Count);
            chat.Files.Clear();
            chat.SavedText = null;
            chat.Draft = "";
        });

    [AvaloniaTheory]
    [InlineData("/copy 0")]
    [InlineData("/copy 2")]
    [InlineData("/copy hello")]
    [InlineData("/copy 1 1")]
    [InlineData("/copy\n1")]
    [InlineData("/paste note")]
    [InlineData("/q /copy")]
    [InlineData("/s /copy 1")]
    [InlineData("/queue edit 1 /paste")]
    public Task DesktopClipboardMalformedAndIndirectRequestsCannotChangeTheClipboardOrModel(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var id = window.Host.CreateInteractiveChat().Id;
            window.Host.Store.Append(id, new("assistant", "Previous answer"));
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            await window.Clipboard!.SetTextAsync("Still here");
            chat.Draft = command;
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Equal(command, chat.Draft);
            Assert.Equal("Still here", await window.Clipboard!.TryGetTextAsync());
            Assert.Empty(chat.Files);
            Assert.Empty(chat.LocalQueue);
            Assert.Single(window.Host.Store.Messages(id));
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task DesktopClipboardPasteStagesJustOneImageAndKeepsDraftText() =>
        WithWindowAsync(async (window, _) =>
        {
            using var stream = AssetLoader.Open(new Uri("avares://Hermes.Desktop/Assets/icon.png"));
            using var image = new Bitmap(stream);
            await window.Clipboard!.SetBitmapAsync(image);
            var chat = window.CurrentChat;
            chat.SavedText = "Caption";
            chat.Draft = "/paste";
            await window.SendAsync();
            Assert.Equal("Caption", chat.Draft);
            var file = Assert.Single(chat.Files);
            Assert.Equal("clipboard.png", file.Name);
            Assert.Equal("image/png", file.MediaType);
            Assert.Contains("draft", chat.Warning);
            Assert.Empty(window.Host.Store.List());
            while (chat.Files.Count < 5) chat.Files.Add(DraftImage);
            chat.Draft = "/paste";
            await window.SendAsync();
            Assert.Equal(5, chat.Files.Count);
            Assert.Equal("/paste", chat.Draft);
            Assert.Contains("five", chat.Warning);
            chat.Files.Clear();
            chat.Draft = "";
            chat.SavedText = null;
        });

    [AvaloniaTheory]
    [InlineData("/paste")]
    [InlineData("/copy")]
    public Task DesktopClipboardConnectedCommandCannotUseThePrivateClipboard(string command) =>
        WithGatewayWindowAsync(false, async (window, _, _, _) =>
        {
            await window.Clipboard!.SetTextAsync("Local content");
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.Contains("idle private chat", chat.Warning);
            Assert.Equal("Local content", await window.Clipboard!.TryGetTextAsync());
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.Files);
            Assert.Null(chat.Id);
            chat.Draft = "";
        });
}
