using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task ImportSkillAsync()
    {
        if (_gateway != null) return;
        var chosen = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Import a skill or package",
            FileTypeFilter = [new FilePickerFileType("Hermes skills") { Patterns = ["SKILL.md", "*.skill", "*.zip"] }]
        });
        if (chosen.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        var catalog = _host.Library.Skills;
        var token = _lifetime.Token;
        var plan = await Task.Run(() => catalog.PreviewImport(path, cancellationToken: token), token);
        await ReviewSkillAsync(plan);
    }

    private async Task ExportSkillAsync(string name)
    {
        if (_gateway != null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Export saved skill to a new archive",
            SuggestedFileName = name + ".zip", DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("Skill package") { Patterns = ["*.zip", "*.skill"] }]
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        var catalog = _host.Library.Skills;
        var token = _lifetime.Token;
        var plan = await Task.Run(() => catalog.PreviewExport(name, path, token), token);
        await ReviewSkillAsync(plan);
    }

    internal async Task ReviewSkillAsync(SkillPackagePreview plan)
    {
        var catalog = _host.Library.Skills;
        var token = _lifetime.Token;
        var sheet = new Sheet("Review skill package", plan.IsExport ? "Export skill" : "Install skill", 740, 740);
        sheet.Form.Children.Add(Ui.Label(plan.Overview, "muted"));
        AddSkillFiles(sheet, plan.Files);
        sheet.Save = () => Task.Run(() => catalog.ApplyAsync(plan, token), token);
        if (!await sheet.OpenAsync(this, sheet.Cancel, token)) return;
        Status.Text = plan.IsExport ? "Exported " + plan.DestinationPath : "Installed skill " + plan.Name;
        if (!plan.IsExport) await SkillsAsync();
    }

    private static void AddSkillFiles(Sheet sheet, IReadOnlyList<SkillPackageFile> contents)
    {
        var files = new ComboBox
        {
            ItemsSource = contents.Select(f => f.RelativePath).ToArray(),
            SelectedItem = "SKILL.md"
        };
        if (files.SelectedIndex < 0) files.SelectedIndex = 0;
        var viewer = Ui.Input(contents[files.SelectedIndex].Content, "Package contents", 14);
        viewer.IsReadOnly = true;
        viewer.FontFamily = Ui.Font("MonoFont");
        files.SelectionChanged += (_, _) =>
        {
            if (files.SelectedIndex < 0) return;
            viewer.Text = contents[files.SelectedIndex].Content;
            viewer.CaretIndex = 0;
        };
        sheet.Form.Children.Add(Ui.Field("File preview", files));
        sheet.Form.Children.Add(viewer);
    }
}
