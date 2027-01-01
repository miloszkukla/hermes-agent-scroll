using Avalonia.Headless.XUnit;
using Hermes.Application;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FreshDraftReopensUnderItsFolderEvenIfTheDefaultChanges(bool withText)
    {
        var root = Directory.CreateTempSubdirectory("HermesProjectDraft-");
        try
        {
            var profile = new Profile(root.FullName);
            var original = Directory.CreateDirectory(Path.Combine(root.FullName, "original")).FullName;
            var later = Directory.CreateDirectory(Path.Combine(root.FullName, "later")).FullName;
            var first = await LaunchDraftWindowAsync(profile);
            first.CurrentChat.Workspace = original;
            if (withText) first.CurrentChat.Draft = "Continue the original project";
            first.CurrentChat.Files.Add(DraftImage);
            await CloseWithDraftsAsync(first, save: true);
            profile.Save(profile.Load() with { Workspace = later });
            var second = await LaunchDraftWindowAsync(profile);
            Assert.Equal(original, second.CurrentChat.Workspace);
            Assert.Equal(later, second.Host.Settings.Workspace);
            Assert.Equal(withText ? "Continue the original project" : "", second.CurrentChat.Draft);
            Assert.Equal(DraftImage, Assert.Single(second.CurrentChat.Files));
            await CloseWithDraftsAsync(second, save: false);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public Task UnknownDraftLocationCannotInheritTheNewDefault() => WithWindowAsync(async (window, _) =>
    {
        Assert.Equal("Copied from another profile", window.CurrentChat.Draft);
        Assert.Null(window.CurrentChat.Workspace);
        Assert.NotNull(window.Host.Settings.Workspace);
        await Task.CompletedTask;
    }, host =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(host.Profile.Root, "elsewhere")).FullName;
        host.Configure(host.Settings with { Workspace = folder });
        FreshDraft.Save(host.Profile, "Earlier draft", folder, "");
        Profile.WriteAtomic(host.Profile.DraftPath, "Copied from another profile");
    });

    [AvaloniaFact]
    public async Task MissingDraftLocationRetainsTheTextAndClearsFileAccess()
    {
        var root = Directory.CreateTempSubdirectory("HermesLostFolder-");
        try
        {
            var profile = new Profile(root.FullName);
            FreshDraft.Save(profile, "Find the folder", Path.Combine(root.FullName, "missing"), "");
            var host = new AgentHost(profile, _ => new FixtureProvider());
            var window = new Views.MainWindow(host);
            window.Show();
            await UntilAsync(() => !string.IsNullOrEmpty(window.ChatCount.Text), "The main window did not finish loading.");
            Assert.Null(window.CurrentChat.Workspace);
            Assert.Equal("Find the folder", window.CurrentChat.Draft);
            Assert.Contains("folder is unavailable", window.CurrentChat.Warning);
            window.Close();
            await UntilAsync(() => !window.IsVisible, "The window did not close.");
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public Task SendingInOneWindowKeepsAnotherWindowsDraft() => WithWindowAsync(async (window, _) =>
    {
        var profile = window.Host.Profile;
        window.CurrentChat.Draft = "This is ready to send";
        FreshDraft.Save(profile, "Keep for tomorrow", null, "");
        await window.SendAsync();
        Assert.Equal("Keep for tomorrow", profile.ReadDraft());
        Assert.Contains(window.CurrentChat.Items, item => item.Source.Content == "This is ready to send");
    });
}
