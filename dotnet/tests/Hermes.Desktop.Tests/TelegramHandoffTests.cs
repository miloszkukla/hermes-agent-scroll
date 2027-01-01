using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Messaging;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private sealed class TransferTime : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _time;
        internal void Advance() => _time = _time.AddSeconds(1);
    }

    private static string? BotSettings(string name) => name switch
    {
        "TELEGRAM_BOT_TOKEN" => "918:test_bot_key",
        "TELEGRAM_ALLOWED_USERS" => "41,42",
        _ => null
    };

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("menu")]
    [InlineData("changed")]
    [InlineData("pause")]
    [InlineData("revoke")]
    public Task DesktopTelegramHomeRequiresAnExactPrivateRequestAndFreshReview(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var routes = new MessagingConversations(host.Profile.Home, host.Settings, read: BotSettings, transferOwner: host);
            var claim = new MessagingTransfer(new("918", "41", "41", "7"), Guid.NewGuid().ToString("N"), 0, null,
                TransferAction.RequestHome, "", () => true, (_, _, _) => false, _ => null,
                journalId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", sentAtUnixSeconds: host.TransferClock.GetUtcNow().ToUnixTimeSeconds());
            await routes.TransferAsync(claim, Token);
            var request = Assert.Single(host.TransferStatus().Candidates);
            var chat = window.CurrentChat;
            chat.Draft = action == "menu" ? "/sethome" : $"/sethome approve {request.Id}";
            var sending = window.SendAsync();
            if (action == "menu")
            {
                var menu = await ModalAsync(window);
                Assert.Equal("Telegram handoff · Hermes", menu.Title);
                Click(ButtonNamed(menu, "Review"));
            }
            var decision = await ModalAsync(window);
            Assert.Equal("Approve destination", decision.Accept.Content);
            var details = Assert.Single(decision.Form.Children.OfType<TextBox>());
            Assert.True(details.IsReadOnly);
            Assert.Contains("Telegram bot   918", details.Text);
            Assert.Contains("Sender   41", details.Text);
            Assert.Contains("Topic   7", details.Text);
            Assert.Contains(request.Id, details.Text);
            Assert.DoesNotContain("test_bot_key", details.Text);
            if (action == "menu") Frame(decision, "telegram-home");
            if (action == "pause") host.Pause.Engage("Later");
            if (action == "changed") chat.Draft = "Something else";
            Click(action == "decline" ? decision.Cancel : decision.Accept);
            await sending;
            Assert.Empty(host.Store.List());
            if (action is "decline" or "changed" or "pause")
            {
                Assert.Null(host.TransferStatus().Home);
                Assert.NotEmpty(chat.Draft);
                chat.Draft = "";
                return;
            }
            Assert.Equal("41", host.TransferStatus().Home?.SenderId);
            Assert.Empty(chat.Draft);
            if (action == "revoke")
            {
                chat.Draft = "/set-home revoke";
                var revoke = window.SendAsync();
                var confirm = await ModalAsync(window);
                Assert.Equal("Revoke destination", confirm.Accept.Content);
                Click(confirm.Accept);
                await revoke;
                Assert.Null(host.TransferStatus().Home);
            }
        }, transferRead: BotSettings);

    [AvaloniaTheory]
    [InlineData("offer")]
    [InlineData("cancel")]
    [InlineData("changed")]
    [InlineData("revoke")]
    [InlineData("pause")]
    [InlineData("edit")]
    public Task DesktopTelegramOnlyTheReviewedNoteCanReachThePinnedTopic(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var routes = new MessagingConversations(host.Profile.Home, host.Settings, read: BotSettings, transferOwner: host);
            var received = new List<string>();
            MessagingTransfer Inbound(TransferAction turn, string topic = "7") =>
                new(new("918", "41", "41", topic), Guid.NewGuid().ToString("N"), 0, null, turn, "", () => true,
                    (_, _, _) => false, _ => null, text => { received.Add(text); return true; },
                    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", sentAtUnixSeconds: host.TransferClock.GetUtcNow().ToUnixTimeSeconds());
            await routes.TransferAsync(Inbound(TransferAction.RequestHome), Token);
            var home = host.PinHome(host.ReviewHome(Assert.Single(host.TransferStatus().Candidates).Id));
            var source = host.CreateInteractiveChat("Unshared title");
            host.Store.Append(source.Id, new("user", "Unshared user text"));
            host.Store.Append(source.Id, new("assistant", "Unshared reply"));
            await window.OpenAsync(source.Id);
            var chat = window.CurrentChat;
            chat.Files.Add(DraftImage);
            const string note = "Please check the release checklist.\nStart with the packaging step.";
            chat.Draft = "/handoff telegram";
            var sending = window.SendAsync();
            try
            {
                var write = await ModalAsync(window);
                Assert.Equal("Review note", write.Accept.Content);
                var input = Assert.Single(write.Form.Children.OfType<TextBox>());
                Assert.True(string.IsNullOrEmpty(input.Text));
                input.Text = note;
                Click(write.Accept);
                var review = await ModalAsync(window);
                var output = Assert.Single(review.Form.Children.OfType<TextBox>());
                Assert.True(output.IsReadOnly);
                Assert.Contains(note, output.Text);
                Assert.Contains(home.Id, output.Text);
                Assert.Contains(source.Id, output.Text);
                Assert.DoesNotContain("Unshared", output.Text);
                Assert.Equal("Make available", review.Accept.Content);
                Assert.Null(host.TransferStatus().Offer);
                Assert.Empty(received);
                if (action == "offer") Frame(review, "telegram-note");
                if (action == "edit")
                {
                    Click(review.Cancel);
                    var edit = await ModalAsync(window);
                    Assert.Equal(note, Assert.Single(edit.Form.Children.OfType<TextBox>()).Text);
                    Click(edit.Cancel);
                    await sending;
                    Assert.Null(host.TransferStatus().Offer);
                    return;
                }
                if (action == "pause") host.Pause.Engage("Later");
                if (action == "changed") host.Store.Append(source.Id, new("user", "New message"));
                if (action == "revoke") host.RevokeHome(home);
                Click(review.Accept);
                await sending;
                Assert.Empty(received);
                if (action is "pause" or "changed" or "revoke")
                {
                    Assert.Null(host.TransferStatus().Offer);
                    Assert.Equal("/handoff telegram", chat.Draft);
                    return;
                }
                Assert.False(host.TransferStatus().Offer!.Pulled);
                if (action == "cancel")
                {
                    chat.Draft = "/handoff cancel";
                    var cancel = window.SendAsync();
                    var sheet = await ModalAsync(window);
                    Click(sheet.Accept);
                    await cancel;
                    Assert.Null(host.TransferStatus().Offer);
                    return;
                }
                await routes.TransferAsync(Inbound(TransferAction.Pull), Token);
                Assert.Empty(received);
                Assert.IsType<TransferTime>(host.TransferClock).Advance();
                await routes.TransferAsync(Inbound(TransferAction.Pull, "8"), Token);
                Assert.Empty(received);
                await routes.TransferAsync(Inbound(TransferAction.Pull), Token);
                var message = Assert.Single(received);
                Assert.Contains(message, output.Text);
                Assert.Contains(note, message);
                Assert.DoesNotContain("Unshared", message);
                Assert.DoesNotContain(source.Id, message);
                Assert.Equal(2, host.Store.Messages(source.Id).Count);
                Assert.True(host.TransferStatus().Offer?.Pulled);
            }
            finally
            {
                Assert.Same(DraftImage, Assert.Single(chat.Files));
                chat.Files.Clear();
                chat.Draft = "";
            }
        }, transferRead: BotSettings);

    [AvaloniaTheory]
    [InlineData("/q /handoff telegram")]
    [InlineData("/s /sethome")]
    [InlineData("/topic status")]
    [InlineData("/handoff unknown-recipient")]
    [InlineData("/handoff cancel")]
    [InlineData("/sethome approve 00000000000000000000000000000000")]
    public Task DesktopTelegramMalformedAndQueuedRequestsNeverBecomeProviderPrompts(string command) =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = command;
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Equal(command, chat.Draft);
            Assert.Empty(chat.LocalQueue);
            Assert.Empty(window.Host.Store.List());
            chat.Draft = "";
        }, transferRead: BotSettings);
}
