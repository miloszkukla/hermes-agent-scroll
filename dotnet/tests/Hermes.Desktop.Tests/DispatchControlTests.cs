using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task DesktopDispatchPauseHoldsFreshDraftAndAttachmentsWithoutCreatingAChat() =>
        WithWindowAsync(async (window, _) =>
        {
            var other = new DispatchPause(window.Host.Profile);
            var chat = window.CurrentChat;
            chat.Draft = "Continue the report";
            chat.Files.Add(DraftImage);
            other.Engage("Changing providers");
            await UntilAsync(() => window.PauseLabel.IsEffectivelyVisible, "A new pause was not observed.");
            await window.SendAsync();
            Assert.Contains("paused", chat.Warning);
            Assert.Equal("Continue the report", chat.Draft);
            Assert.Equal(DraftImage, Assert.Single(chat.Files));
            Assert.Empty(window.Host.Store.List());
            Frame(window, "pause-draft");
            Assert.True(other.Resume());
            await UntilAsync(() => !window.PauseLabel.IsVisible, "The local pause was not lifted.");
            Assert.Null(chat.Warning);
            Assert.Null(chat.Id);
            await window.SendAsync();
            Assert.Equal("Continue the report", Assert.Single(chat.Items, item => item.IsUser).Text);
            Assert.Equal(DraftImage, Assert.Single(window.Host.Store.Messages(chat.Id!).Single(row => row.Role == "user").Attachments!));
        }, host => host.Configure(host.Settings with { Vision = true }));

    [AvaloniaFact]
    public Task DesktopDispatchPauseDuringStreamingHoldsApprovedQueueUntilExplicitReview() =>
        WithWindowAsync(async (window, provider) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "Pause to add more work";
            var running = window.SendAsync();
            try
            {
                await provider.Streaming.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
                await UntilAsync(() => chat.CanSteer, "The initial turn did not commit.");
                chat.Draft = "This must stay held";
                chat.Files.Add(DraftImage);
                await window.QueueLocalDraftAsync(chat);
                Assert.Equal("Queue · 1", chat.QueueLabel);
                chat.Draft = "/pause Scheduled maintenance";
                await window.SendAsync();
                Assert.True(chat.Busy);
                Assert.True(window.PauseLabel.IsVisible);
                Assert.Equal("Scheduled maintenance", window.Host.Pause.Read().Reason);
                Assert.Empty(chat.Draft);
                Assert.Equal("Held · 1", chat.QueueLabel);
                chat.Draft = "Do not steer";
                await window.SteerAsync();
                Assert.Equal("Do not steer", chat.Draft);
                Assert.Null(chat.FollowUp);
                var queued = window.ReviewLocalQueueAsync(chat);
                var preview = await ModalAsync(window);
                Assert.False(preview.Accept.IsVisible);
                Click(preview.Cancel);
                await queued;
            }
            finally { provider.Finish.TrySetResult(); }
            await running;
            Assert.Equal("Finished", chat.Items.Last().Text);
            chat.Draft = "/pause off";
            await window.SendAsync();
            Assert.False(window.Host.Pause.IsPaused);
            Assert.Equal("Held · 1", chat.QueueLabel);
            Assert.Single(chat.Items, item => item.IsUser);
            var resume = window.ReviewLocalQueueAsync(chat);
            Click((await ModalAsync(window)).Accept);
            await resume;
            Assert.Null(chat.QueueLabel);
            Assert.Equal(["Pause to add more work", "This must stay held"],
                chat.Items.Where(item => item.IsUser).Select(item => item.Text));
            Assert.Equal(DraftImage, Assert.Single(chat.Items.Last(item => item.IsUser).Source.Attachments!));
        }, host => host.Configure(host.Settings with { Vision = true }));

    [AvaloniaFact]
    public Task DesktopDispatchPauseDoesNotClearAnotherScopeOrSilentlyOverrideAnotherWindow() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var other = new DispatchPause(new Profile(host.Profile.Root, "second"));
            var work = window.ManageDispatchAsync();
            var dialog = await ModalAsync(window);
            var scope = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>());
            scope.SelectedIndex = 1;
            SetupInput(dialog, "Optional reason").Text = "Switching to a new endpoint";
            Assert.Equal("Pause all", dialog.Accept.Content);
            Frame(dialog, "pause-work");
            Click(dialog.Accept);
            await work;
            Assert.True(other.IsPaused);
            Assert.False(host.Pause.Read().ProfilePaused);
            var chat = window.CurrentChat;
            chat.Draft = "/pause Check this profile";
            await window.SendAsync();
            Assert.True(host.Pause.Read().ProfilePaused);
            chat.Draft = "/pause off";
            await window.SendAsync();
            Assert.False(host.Pause.Read().ProfilePaused);
            Assert.True(other.IsPaused);
            Assert.Contains("All local agents", chat.Warning);
            chat.Draft = "/pause status";
            var status = window.SendAsync();
            dialog = await ModalAsync(window);
            Assert.Equal("Resume all", dialog.Accept.Content);
            Frame(dialog, "resume-work");
            other.Engage("A different maintenance window", global: true);
            Click(dialog.Accept);
            await UntilAsync(() => dialog.Error.IsVisible, "Stale confirmation was accepted.");
            Assert.True(other.IsPaused);
            Click(dialog.Cancel);
            await status;
            Assert.True(window.PauseLabel.IsVisible);
            Assert.Empty(host.Store.List());
        });

    [AvaloniaFact]
    public Task DesktopDispatchPauseIsAnExactCommandAndCanBeEscaped() =>
        WithWindowAsync(async (window, _) =>
        {
            var chat = window.CurrentChat;
            chat.Draft = "//pause off";
            await window.SendAsync();
            Assert.False(window.Host.Pause.IsPaused);
            Assert.Equal("/pause off", Assert.Single(chat.Items, item => item.IsUser).Text);
            chat.Draft = "/paused";
            await window.SendAsync();
            Assert.False(window.Host.Pause.IsPaused);
            Assert.Equal("/paused", chat.Draft);
            chat.Draft = "/PAUSE";
            await window.SendAsync();
            Assert.True(window.Host.Pause.IsPaused);
            chat.Draft = "/pause resume";
            await window.SendAsync();
            Assert.False(window.Host.Pause.IsPaused);
            Assert.Single(chat.Items, item => item.IsUser);
        });
}
