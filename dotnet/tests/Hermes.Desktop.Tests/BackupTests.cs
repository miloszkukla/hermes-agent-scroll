using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Backup;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<Sheet> BackupStageAsync(MainWindow window, string title)
    {
        await UntilAsync(() => window.OwnedWindows.OfType<Sheet>().Any(s =>
            s.IsVisible && (s.Title == title + " · Hermes" || s.Error.IsVisible)), "Missing backup stage " + title);
        var dialog = await ModalAsync(window);
        Assert.False(dialog.Error.IsVisible, dialog.Error.Text);
        Assert.Equal(title + " · Hermes", dialog.Title);
        return dialog;
    }

    [AvaloniaFact]
    public Task DesktopBackupPreviewsThenRestoresToAnotherProfileWithPausedRoutines() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var path = Path.Combine(host.Profile.Root, "copy.zip");
        var id = host.CreateChat("Shared history").Id;
        host.Store.SaveDraft(id, "Write this later");
        host.Routines.Create(new("Monthly review", "Check my notes.", "every 2h"));
        var bundles = Directory.CreateDirectory(Path.Combine(host.Profile.Home, "skill-bundles"));
        File.WriteAllText(Path.Combine(bundles.FullName, "weekly.yml"), "skills: [one, two]\ninstruction: private bundle contents");
        var backup = window.BackupAsync(false);
        var options = await ModalAsync(window);
        options.Form.GetVisualDescendants().OfType<TextBox>().Single().Text = path;
        Click(options.Accept);
        var review = await BackupStageAsync(window, "Review backup");
        Assert.False(File.Exists(path));
        Assert.Contains(review.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("unencrypted") == true);
        Assert.Contains(review.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("1 bundle") == true);
        Assert.DoesNotContain(review.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("private bundle contents") == true);
        Frame(review, "backup-preview");
        Click(review.Accept);
        await UntilAsync(() => backup.IsCompleted || review.Error.IsVisible, "Backup did not finish.");
        Assert.False(review.Error.IsVisible, review.Error.Text);
        await backup;
        Assert.True(File.Exists(path));
        var restore = window.BackupAsync(true);
        var choose = await ModalAsync(window);
        var fields = choose.Form.GetVisualDescendants().OfType<TextBox>().ToList();
        fields[0].Text = path;
        fields[1].Text = "recovered";
        Click(choose.Accept);
        var restorePlan = await BackupStageAsync(window, "Review restore");
        Assert.Contains(restorePlan.Form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("1 bundle") == true);
        Assert.DoesNotContain("recovered", host.Profile.Names());
        Click(restorePlan.Accept);
        var switchTo = await BackupStageAsync(window, "Agent restored");
        Click(switchTo.Cancel);
        await restore;
        Assert.Same(host, window.Host);
        Assert.False(Assert.Single(host.Routines.List()).Paused);
        using var copy = new AgentHost(new Profile(host.Profile.Root, "recovered"));
        Assert.Equal(["one", "two"], Assert.Single(copy.Bundles.List()).Skills);
        Assert.Equal(AccessMode.Chat, copy.Settings.Access);
        Assert.True(Assert.Single(copy.Routines.List()).Paused);
        Assert.Equal("Write this later", copy.Store.Get(id)?.Draft);
        Assert.Equal("Shared history", copy.Store.Get(id)?.Title);
    });

    [AvaloniaFact]
    public Task DesktopBackupCanBeCancelledAtPreviewWithoutWritingAnArchive() => WithWindowAsync(async (window, _) =>
    {
        string path = Path.Combine(window.Host.Profile.Root, "never.zip");
        window.CurrentChat.Draft = "/backup";
        var backup = window.SendAsync();
        var options = await ModalAsync(window);
        options.Form.GetVisualDescendants().OfType<TextBox>().Single().Text = path;
        Click(options.Accept);
        var preview = await BackupStageAsync(window, "Review backup");
        Click(preview.Cancel);
        await backup;
        Assert.False(File.Exists(path));
        Assert.Empty(window.Host.Store.List());
    });

    [AvaloniaFact]
    public Task DesktopBackupCapturesOpenAttachmentsAndOnlyLocalSavedInputs() => WithWindowAsync(async (window, _) =>
    {
        var host = window.Host;
        var path = Path.Combine(host.Profile.Root, "local-drafts.zip");
        var id = host.CreateChat("Saved local input").Id;
        host.Store.SaveDraft(id, "For the existing chat");
        var parked = DraftImage with { Name = "parked.gif" };
        SavedInputs.Save(host.Profile, "local", [new SavedInput("chat", id, "", [parked], false)]);
        SavedInputs.Save(host.Profile, "gateway", [new SavedInput("chat", id, "Connected draft", [DraftImage], false)]);
        window.CurrentChat.Draft = "For the new composer";
        window.CurrentChat.Workspace = host.Profile.Root;
        window.CurrentChat.Files.Add(DraftImage);
        var writing = window.BackupAsync(false);
        var options = await ModalAsync(window);
        options.Form.GetVisualDescendants().OfType<TextBox>().Single().Text = path;
        Click(options.Accept);
        var review = await BackupStageAsync(window, "Review backup");
        Assert.Contains(review.Form.Children.OfType<TextBlock>(), t => t.Text == "2 attachments in unsent local drafts");
        Click(review.Accept);
        await UntilAsync(() => writing.IsCompleted || review.Error.IsVisible, "Backup did not finish.");
        Assert.False(review.Error.IsVisible, review.Error.Text);
        await writing;
        Assert.Equal(DraftImage, Assert.Single(window.CurrentChat.Files));
        Assert.Equal(parked, Assert.Single(Assert.Single(SavedInputs.Local(host.Profile)).Files));
        Assert.Equal("Connected draft", SavedInputs.Take(host.Profile, "gateway", "chat", id)?.Text);
        var plan = ProfileBackup.PreviewRestore(path, host.Profile.Root, "copy", Token);
        var restored = ProfileBackup.Restore(plan, Token);
        Assert.Null(SavedInputs.Take(restored, "gateway", "chat", id));
        var recovered = await LaunchDraftWindowAsync(restored);
        try
        {
            Assert.Equal("For the new composer", recovered.CurrentChat.Draft);
            Assert.Equal(DraftImage, Assert.Single(recovered.CurrentChat.Files));
            Assert.Null(recovered.CurrentChat.Workspace);
            Assert.Null(recovered.CurrentChat.Id);
            await recovered.OpenAsync(id);
            Assert.Equal(parked, Assert.Single(recovered.CurrentChat.Files));
            Assert.Equal("For the existing chat", recovered.CurrentChat.Draft);
            Assert.Empty(recovered.Host.Store.Messages(id));
            Assert.Single(recovered.Host.Store.List());
        }
        finally { await CloseWithDraftsAsync(recovered, save: false); }
    });

    [AvaloniaFact]
    public async Task DesktopBackupRetainsAClosedNewDraftBeforeItIsReopened()
    {
        var root = Directory.CreateTempSubdirectory("HermesBackupDraft-");
        try
        {
            var source = new Profile(root.FullName);
            var first = await LaunchDraftWindowAsync(source);
            first.CurrentChat.Draft = "Open after backup";
            first.CurrentChat.Files.Add(DraftImage);
            await CloseWithDraftsAsync(first, save: true);
            var archive = ProfileBackup.Create(ProfileBackup.Preview(source, Path.Combine(root.FullName, "draft.zip"), Token), Token);
            Assert.Single(SavedInputs.Local(source));
            var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(archive, root.FullName, "restored", Token), Token);
            var second = await LaunchDraftWindowAsync(copy);
            try
            {
                Assert.Equal("Open after backup", second.CurrentChat.Draft);
                Assert.Equal(DraftImage, Assert.Single(second.CurrentChat.Files));
                Assert.Empty(second.Host.Store.List());
            }
            finally { await CloseWithDraftsAsync(second, save: false); }
        }
        finally { root.Delete(true); }
    }
}
