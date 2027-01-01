using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("ordinary")]
    [InlineData("session")]
    [InlineData("new")]
    public Task DesktopStartupChecksOnlyBeforeExposingAnOrdinaryPrivateEditor(string kind) =>
        WithWindowAsync(async (_, _) =>
        {
            var root = Directory.CreateTempSubdirectory("HermesStart-");
            try
            {
                var host = new AgentHost(new Profile(root.FullName));
                var selected = host.CreateInteractiveChat("Selected");
                host.ArchiveInteractiveChat(selected.Id, true);
                var launch = new DesktopLaunch(Session: kind == "session" ? selected.Id : null, NewChat: kind == "new");
                var window = new MainWindow(host, launch, startPrivateClient: true);
                try
                {
                    Assert.Equal(kind == "ordinary", window.StartingProfile.IsVisible);
                    Assert.Equal(kind != "ordinary", window.Shell.IsVisible);
                    window.Show();
                    await UntilAsync(() => !window.StartingProfile.IsVisible && !string.IsNullOrEmpty(window.ChatCount.Text),
                        "The startup check did not expose a chat.");
                    Assert.True(window.Shell.IsVisible);
                    Assert.Equal(kind == "session" ? selected.Id : null, window.CurrentChat.Id);
                    Assert.True(host.Store.Get(selected.Id)!.Archived);
                    Assert.Null(host.Retention.Status(Token).LastRun);
                    Assert.Equal(kind == "ordinary" && host.Retention.Status(Token).ShouldAsk, window.DiskReminder.IsVisible);
                }
                finally
                {
                    window.Close();
                    await UntilAsync(() => !window.IsVisible, "The startup window did not close.");
                }
            }
            finally { root.Delete(true); }
        });

    [AvaloniaFact]
    public Task DesktopRetentionStatusRequiresASeparateExplicitDecision() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = window.CurrentChat;
        var old = host.CreateInteractiveChat("Keep earlier archives");
        host.ArchiveInteractiveChat(old.Id, true);
        chat.Draft = "/autoprune status";
        chat.Files.Add(DraftImage);
        var viewing = window.SendAsync();
        var status = await ModalAsync(window);
        Assert.Equal("Automatic chat deletion · Hermes", status.Title);
        Assert.Equal(RetentionChoice.Undecided, host.Retention.Status(Token).Choice);
        Frame(status, "retention-status");
        Click(ButtonNamed(status, "Review deletion"));
        var confirm = await ModalAsync(window);
        Assert.Equal("Review chat retention · Hermes", confirm.Title);
        Assert.Equal("Enable automatic deletion", confirm.Accept.Content);
        var terms = Assert.Single(confirm.Form.Children.OfType<TextBox>());
        Assert.True(terms.IsReadOnly);
        Assert.Contains("90 full days", terms.Text);
        Assert.Contains("no undo", terms.Text);
        Assert.Contains("Earlier archives stay protected", terms.Text);
        Frame(confirm, "retention-review");
        Click(confirm.Cancel);
        await viewing;
        Assert.False(host.Retention.Status(Token).Enabled);
        Assert.Equal("/autoprune status", chat.Draft);
        chat.Draft = "/autoprune on";
        var enabling = window.SendAsync();
        Click((await ModalAsync(window)).Accept);
        await enabling;
        Assert.True(chat.IsNotice, chat.Warning);
        Assert.Empty(chat.Draft);
        Assert.Same(DraftImage, Assert.Single(chat.Files));
        var active = host.Retention.Status(Token);
        Assert.True(active.Enabled, active.Summary);
        Assert.Null(active.LastRun);
        Assert.Equal(0, active.EligibleCount);
        Assert.True(host.Store.Get(old.Id)!.Archived);
        chat.Draft = "/autoprune";
        var revoking = window.SendAsync();
        status = await ModalAsync(window);
        Click(ButtonNamed(status, "Keep all chats"));
        confirm = await ModalAsync(window);
        Assert.True(host.Retention.Status(Token).Enabled);
        Click(confirm.Accept);
        await revoking;
        Assert.Equal(RetentionChoice.Off, host.Retention.Status(Token).Choice);
        Assert.True(host.Store.Get(old.Id)!.Archived);
        Assert.Empty(host.Store.List());
    });

    [AvaloniaTheory]
    [InlineData("owner")]
    [InlineData("draft")]
    [InlineData("receipt")]
    [InlineData("pause")]
    public Task DesktopRetentionCannotEnableAfterAChange(string change) => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        var host = window.Host;
        chat.Draft = "/autoprune enable";
        var enabling = window.SendAsync();
        var review = await ModalAsync(window);
        using var owner = change == "owner" ? new AgentHost(new Profile(host.Profile.Root, host.Profile.Name)) : null;
        switch (change)
        {
            case "draft": chat.Draft = "A later message"; break;
            case "receipt": host.Retention.Apply(host.Retention.Review("off", Token), Token); break;
            case "pause": host.Pause.Engage(); break;
        }
        Click(review.Accept);
        await enabling;
        Assert.False(host.Retention.Status(Token).Enabled);
        Assert.Equal(change == "draft" ? "A later message" : "/autoprune enable", chat.Draft);
        Assert.Empty(host.Store.List());
    });

    [AvaloniaFact]
    public Task DesktopRetentionSnoozeDoesNotEnableAnyDeletion() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var chat = window.CurrentChat;
        var before = DateTimeOffset.UtcNow;
        chat.Draft = "/autoprune later";
        var snooze = window.SendAsync();
        var sheet = await ModalAsync(window);
        Assert.Equal("Snooze reminder", sheet.Accept.Content);
        Click(sheet.Accept);
        await snooze;
        Assert.True(chat.IsNotice, chat.Warning);
        var status = host.Retention.Status(Token);
        Assert.False(status.Enabled);
        Assert.False(status.ShouldAsk);
        Assert.InRange(status.SnoozedUntil!.Value, before.AddDays(7), DateTimeOffset.UtcNow.AddDays(7));
        Assert.Null(status.LastRun);
        Assert.Empty(host.Store.List());
    });

    [AvaloniaTheory]
    [InlineData("/autoprune on now")]
    [InlineData("/autoprune delete")]
    [InlineData("/autoprune --yes")]
    [InlineData("/s /autoprune yes")]
    [InlineData("/q /autoprune on")]
    [InlineData("/q edit 1 /AUTOPRUNE later")]
    public Task DesktopRetentionRejectsUnreviewedCommands(string text) => WithWindowAsync(async (window, _) =>
    {
        var chat = window.CurrentChat;
        chat.Draft = text;
        await window.SendAsync();
        Assert.True(chat.HasWarning);
        Assert.False(chat.IsNotice);
        Assert.Equal(text, chat.Draft);
        Assert.Empty(chat.LocalQueue);
        Assert.Equal(RetentionChoice.Undecided, window.Host.Retention.Status(Token).Choice);
        Assert.Empty(window.Host.Store.List());
    });
}
