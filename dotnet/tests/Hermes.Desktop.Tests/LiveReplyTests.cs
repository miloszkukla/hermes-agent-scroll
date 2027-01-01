using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("finish")]
    [InlineData("disconnect")]
    [InlineData("navigate")]
    [InlineData("invalid")]
    public Task DesktopLiveViewerKeepsAnInertPreviewSeparateFromItsDraftAndSavedHistory(string action) =>
        WithWindowAsync(async (window, _) =>
        {
            var provider = new FixtureProvider();
            using var owner = new AgentHost(window.Host.Profile, _ => provider);
            var id = owner.CreateInteractiveChat("Release review").Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            using var share = owner.ArmLiveReply(id);
            chat.Draft = "Questions for later";
            var opening = window.LiveControlAsync(chat);
            var menu = await ModalAsync(window);
            Click(ButtonNamed(menu, "Watch a reply"));
            var watch = await ModalAsync(window);
            var invitation = Assert.Single(watch.Form.Children.OfType<TextBox>());
            Assert.Equal('●', invitation.PasswordChar);
            Assert.False(invitation.IsUndoEnabled);
            invitation.Text = action == "invalid" ? "malformed" : share.Invitation;
            Click(watch.Accept);
            await opening;
            Assert.True(string.IsNullOrEmpty(invitation.Text));
            Assert.Equal("Questions for later", chat.Draft);
            if (action == "invalid")
            {
                Assert.False(chat.HasLiveStatus);
                Assert.Contains("complete single-use", chat.Warning);
                Assert.Empty(owner.Store.Messages(id));
                return;
            }

            await UntilAsync(() => share.Connected, "The viewer did not join the waiting owner.");
            window.CommandMenu(window.Chat.Composer);
            Assert.Contains("Disconnect live viewing", chat.Warning);
            Assert.True(chat.HasLiveStatus);
            await window.SendAsync();
            Assert.Empty(owner.Store.Messages(id));
            Assert.Equal("Questions for later", chat.Draft);
            Assert.Contains("Only the owner", chat.Warning);
            chat.Warning = null;
            var run = owner.SendAsync(id, "Pause for review",
                new TurnCallbacks(Approve: (_, _) => Task.FromResult(false)) { LiveReply = share }, cancellationToken: Token);
            try
            {
                await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                await UntilAsync(() => chat.WorkingElsewhere && chat.LiveText == "In progress", "The matching live preview was unavailable.");
                Assert.Equal("Pause for review", Assert.Single(chat.Items).Text);
                Assert.Equal("Pause for review", Assert.Single(owner.Store.Messages(id), m => m.Role == "user").Content);
                Assert.DoesNotContain(owner.Store.Messages(id), m => m.Role == "assistant");
                Assert.Equal("Questions for later", chat.Draft);
                Assert.False(chat.Busy);
                Assert.False(chat.CanSteer);
                Assert.False(window.Chat.SendButton.IsEnabled);
                if (action == "finish") Frame(window, "live-preview");
                if (action is "disconnect" or "navigate")
                {
                    if (action == "navigate") await window.OpenAsync(owner.CreateInteractiveChat("Other").Id);
                    else Click(window.Chat.EndPreviewButton);
                    Assert.Null(chat.LiveText);
                    Assert.Null(chat.LiveStatus);
                    Assert.False(run.IsCompleted);
                }
            }
            finally { provider.Finish.TrySetResult(); }
            Assert.Equal("Finished", (await run).Content);
            if (action == "navigate") await window.OpenAsync(id);
            await UntilAsync(() => !window.CurrentChat.WorkingElsewhere && !window.CurrentChat.HasLiveStatus &&
                window.CurrentChat.Items.Count == 2, "The saved answer did not replace the live preview.");
            Assert.Equal("Finished", window.CurrentChat.Items.Last().Text);
            Assert.Equal("Questions for later", window.CurrentChat.Draft);
            Assert.Null(window.CurrentChat.LiveText);
            Assert.Equal(new[] { "Pause for review", "Finished" },
                owner.Store.Messages(id).Where(m => m.Role is "user" or "assistant").Select(m => m.Content));
        });

    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("revoke")]
    [InlineData("nobody")]
    [InlineData("send")]
    [InlineData("stop")]
    [InlineData("files")]
    public Task DesktopLiveShareOnlyTakesTheNextDirectTextTurnAndDisconnectDoesNotStopTheOwner(string action) =>
        WithWindowAsync(async (window, provider) =>
        {
            using var viewer = new AgentHost(window.Host.Profile);
            var id = window.Host.CreateInteractiveChat("Release review").Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "/live share";
            var opening = window.SendAsync();
            var review = await ModalAsync(window);
            Assert.Equal("Share the next reply? · Hermes", review.Title);
            Assert.Empty(review.Form.Children.OfType<TextBox>());
            if (action == "decline")
            {
                Click(review.Cancel);
                await opening;
                Assert.Equal("/live share", chat.Draft);
                Assert.False(chat.HasLiveStatus);
                return;
            }
            if (action == "send") Frame(review, "live-consent");
            Click(review.Accept);
            var reveal = await ModalAsync(window);
            var field = Assert.Single(reveal.Form.Children.OfType<TextBox>());
            Assert.True(field.IsReadOnly);
            string invitation = field.Text!;
            Assert.True(LiveReplyShare.ValidInvitation(invitation));
            Click(action == "revoke" ? reveal.Cancel : reveal.Accept);
            await opening;
            Assert.True(string.IsNullOrEmpty(field.Text));
            if (action == "revoke")
            {
                Assert.False(chat.HasLiveStatus);
                Assert.Empty(viewer.Store.Messages(id));
                return;
            }
            Assert.True(chat.HasLiveStatus);
            Assert.Equal("", chat.Draft);
            if (action == "nobody")
            {
                chat.Draft = "Preserve this";
                await window.SendAsync();
                Assert.Equal("Preserve this", chat.Draft);
                Assert.Empty(viewer.Store.Messages(id));
                Assert.Contains("No viewer", chat.Warning);
                window.EndLiveView(chat);
                return;
            }

            using var done = CancellationTokenSource.CreateLinkedTokenSource(Token);
            done.CancelAfter(TimeSpan.FromSeconds(30));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observing = viewer.ObserveLiveReplyAsync(id, invitation, frame =>
            {
                ready.TrySetResult();
                if (frame.Text == "In progress") partial.TrySetResult();
            }, done.Token);
            try
            {
                await ready.Task.WaitAsync(done.Token);
                chat.Draft = "Pause to preview";
                if (action == "files")
                {
                    chat.Files.Add(DraftImage);
                    await window.SendAsync();
                    Assert.Empty(viewer.Store.Messages(id));
                    Assert.Same(DraftImage, Assert.Single(chat.Files));
                    chat.Files.Clear();
                    window.EndLiveView(chat);
                    return;
                }
                var run = window.SendAsync();
                await partial.Task.WaitAsync(done.Token);
                if (action == "stop")
                {
                    chat.Draft = "/live stop";
                    await window.SendAsync();
                    Assert.True(chat.Busy);
                    Assert.False(chat.HasLiveStatus);
                }
                provider.Finish.TrySetResult();
                await run;
                Assert.Equal("Finished", chat.Items.Last().Text);
                Assert.False(chat.HasLiveStatus);
                Assert.Equal(new[] { "Pause to preview", "Finished" },
                    viewer.Store.Messages(id).Where(m => m.Role is "user" or "assistant").Select(m => m.Content));
            }
            finally
            {
                provider.Finish.TrySetResult();
                window.EndLiveView(chat);
                await done.CancelAsync();
                await observing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        });

    [AvaloniaTheory]
    [InlineData("/q /live share")]
    [InlineData("/steer /live watch")]
    [InlineData("/live watch never-put-an-invitation-here")]
    [InlineData("Accidental paste hermes-live:partial")]
    [InlineData("/q hermes-live:partial")]
    public Task DesktopLiveInvitationsAndControlsNeverBecomeMessagesOrQueueEntries(string text) =>
        WithWindowAsync(async (window, _) =>
        {
            var id = window.Host.CreateChat("Private").Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = text;
            await window.SendAsync();
            Assert.True(chat.HasWarning);
            Assert.Equal(text, chat.Draft);
            Assert.DoesNotContain("hermes-live:", chat.Warning);
            Assert.Empty(window.Host.Store.Messages(id));
            Assert.Empty(window.Host.Store.QueuedInputs(id));
            if (text.Contains("hermes-live:", StringComparison.Ordinal))
            {
                await window.FreshAsync();
                Assert.DoesNotContain("hermes-live:", window.Host.Store.Get(id)?.Draft ?? "");
            }
        });
}
