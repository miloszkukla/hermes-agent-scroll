using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Hermes.Application;
using Hermes.Backup;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task BackupAsync(bool restore)
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to manage profile backups.");
        var host = _host;
        var form = new Sheet(restore ? "Restore a backup" : "Back up this agent", "Preview", 640, 450);
        var path = Ui.Input(null, "Full path to a ZIP archive");
        var name = Ui.Input(null, "New agent name");
        var type = new FilePickerFileType("Hermes backup") { Patterns = ["*.zip"] };
        var browse = Ui.Button("Browse…", async (_, _) =>
        {
            try
            {
                if (restore)
                {
                    var items = await form.StorageProvider.OpenFilePickerAsync(new()
                    {
                        Title = "Choose a Hermes backup", FileTypeFilter = [type]
                    });
                    if (items.FirstOrDefault()?.TryGetLocalPath() is { } source) path.Text = source;
                }
                else
                {
                    var file = await form.StorageProvider.SaveFilePickerAsync(new()
                    {
                        Title = "Choose a new backup file", DefaultExtension = "zip", FileTypeChoices = [type],
                        SuggestedFileName = $"hermes-{host.Profile.Name}-{DateTime.Now:yyyyMMdd-HHmmss}.zip"
                    });
                    if (file?.TryGetLocalPath() is { } destination) path.Text = destination;
                }
            }
            catch (Exception ex) { form.Fail(ex); }
        }, "outline");
        form.Form.Children.Add(Ui.Label(restore
            ? "Choose a native Hermes backup you trust. It will be restored under a new name. Existing agents stay unchanged."
            : $"Back up “{host.Profile.Name}” to a new, unencrypted ZIP file. Keep this archive private. Review its contents before creating it.", "muted"));
        form.Form.Children.Add(Ui.Field(restore ? "Backup file" : "Save to", Ui.Columns(path, browse, "*,Auto")));
        if (restore) form.Form.Children.Add(Ui.Field("New agent", name));
        else form.Form.Children.Add(Ui.Label("Choose a location outside the agent profiles. Existing files cannot be overwritten.", "muted"));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        BackupPreview? plan = null;
        bool reading = false;
        form.Closing += (_, _) => { if (reading) lifetime.Cancel(); };
        form.Save = async () =>
        {
            var archive = path.Text ?? "";
            var target = name.Text?.Trim() ?? "";
            if (!Path.IsPathFullyQualified(archive)) throw new ArgumentException("Enter a full path or choose a ZIP file.");
            if (!restore)
                foreach (var chat in DraftChats()) await SaveDraftAsync(chat);
            var pending = restore ? [] : DraftChats().Where(c => !c.Remote && c.Files.Count != 0)
                .Select(SnapshotInput).ToArray();
            reading = true;
            form.Form.IsEnabled = false;
            form.Accept.Content = "Reading…";
            try
            {
                plan = await Task.Run(() => restore
                    ? ProfileBackup.PreviewRestore(archive, host.Profile.Root, target, token)
                    : ProfileBackup.Preview(host.Profile, archive, token, pending, host.Bundles), token);
            }
            finally
            {
                reading = false;
                form.Accept.Content = "Preview";
                form.Form.IsEnabled = true;
            }
        };
        if (!await form.OpenAsync(this, path, token) || plan == null || token.IsCancellationRequested) return;
        if (_host != host || _gateway != null || _closing) return;
        await ReviewBackupAsync(plan);
    }

    private async Task ReviewBackupAsync(BackupPreview plan)
    {
        var restore = plan.IsRestore;
        var caption = restore ? "Restore agent" : "Create backup";
        var sheet = new Sheet(restore ? "Review restore" : "Review backup", caption, 745, 760);
        var heading = restore ? $"Restore “{plan.SourceProfile}” as “{plan.DestinationProfile}”" : $"Back up “{plan.SourceProfile}”";
        sheet.Form.Children.Add(Ui.Label(heading, "section"));
        sheet.Form.Children.Add(new SelectableTextBlock { Text = plan.ArchivePath, TextWrapping = TextWrapping.Wrap });
        if (restore) sheet.Form.Children.Add(Ui.Label(plan.DestinationHome ?? "", "muted"));
        sheet.Form.Children.Add(Ui.Label($"{plan.FileCount:N0} FILES   ·   {plan.TotalBytes:N0} BYTES", "signal"));
        sheet.Form.Children.Add(Ui.Label($"{Ui.Quantity(plan.LocalAttachments, "attachment")} in unsent local drafts", "section"));
        sheet.Form.Children.Add(Ui.Label($"{Ui.Quantity(plan.Sessions, "chat")}   ·   {Ui.Quantity(plan.QueuedInputs, "queued message")}   ·   {Ui.Quantity(plan.Projects, "project")}\n" +
            $"{Ui.Quantity(plan.Tasks, "task")}   ·   {Ui.Quantity(plan.Routines, "routine")}   ·   {Ui.Quantity(plan.Skills, "skill")}   ·   {Ui.Quantity(plan.Bundles, "bundle")}"));
        var notices = new StackPanel { Spacing = 8 };
        foreach (var warning in plan.Warnings) notices.Children.Add(Ui.Label(warning, "muted"));
        sheet.Form.Children.Add(notices);
        sheet.Form.Children.Add(new Expander
        {
            Header = "Included files", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Content = new SelectableTextBlock
            {
                Text = string.Join('\n', plan.Files), TextWrapping = TextWrapping.Wrap, FontFamily = Ui.Font("MonoFont"),
                FontSize = 12
            }
        });
        Profile? restored = null;
        bool writing = false;
        sheet.Closing += (_, e) => { if (writing) e.Cancel = true; };
        sheet.Save = async () =>
        {
            writing = true;
            sheet.Cancel.IsEnabled = false;
            sheet.Accept.Content = restore ? "Restoring…" : "Writing…";
            try
            {
                var token = _lifetime.Token;
                if (restore) restored = await Task.Run(() => ProfileBackup.Restore(plan, token), token);
                else await Task.Run(() => ProfileBackup.Create(plan, token), token);
            }
            finally
            {
                writing = false;
                sheet.Cancel.IsEnabled = true;
                sheet.Accept.Content = caption;
            }
        };
        if (!await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token)) return;
        if (restored == null) Status.Text = "Backup saved to " + plan.ArchivePath;
        else
        {
            Status.Text = "Restored agent " + restored.Name;
            if (await ConfirmAsync("Agent restored", $"Switch to “{restored.Name}” now? This agent starts in chat-only mode with routines paused.", "Switch"))
                await SwitchProfileAsync(restored.Name);
        }
    }
}
