using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Hermes.Migration;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task ImportProfileAsync()
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device before importing a profile.");
        var selected = await StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = "Choose an agent home folder", AllowMultiple = false
        });
        if (selected.FirstOrDefault()?.TryGetLocalPath() is not { } source) return;
        await ImportProfileAsync(source);
    }

    internal async Task ImportProfileAsync(string source)
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device before importing a profile.");
        var root = _host.Profile.Root;
        var options = new Sheet("Import a profile", "Preview", 650, 730);
        (MigrationKind Kind, string Name)[] sourceTypes =
        {
            (MigrationKind.Hermes, "Hermes Agent"), (MigrationKind.OpenClaw, "OpenClaw"),
            (MigrationKind.ClaudeCode, "Claude Code"), (MigrationKind.Codex, "Codex CLI"), (MigrationKind.Cursor, "Cursor")
        };
        var detected = Path.GetFileName(Path.TrimEndingDirectorySeparator(source)).ToLowerInvariant() switch
        {
            ".claude" => MigrationKind.ClaudeCode,
            ".codex" => MigrationKind.Codex,
            ".cursor" => MigrationKind.Cursor,
            ".openclaw" => MigrationKind.OpenClaw,
            _ when new[] { "openclaw.json", "clawdbot.json", "moltbot.json" }
                .Any(file => File.Exists(Path.Combine(source, file))) => MigrationKind.OpenClaw,
            _ => MigrationKind.Hermes
        };
        var kind = new ComboBox
        {
            ItemsSource = sourceTypes.Select(item => item.Name).ToArray(),
            SelectedIndex = Array.FindIndex(sourceTypes, item => item.Kind == detected)
        };
        var name = Ui.Input("imported", "New agent name");
        var settings = new CheckBox { Content = "Supported provider settings and model", IsChecked = true };
        var identity = new CheckBox { Content = "Agent identity (SOUL.md)", IsChecked = true };
        var memory = new CheckBox { Content = "Memory and user preferences", IsChecked = true };
        var skills = new CheckBox { Content = "Personal skill guides", IsChecked = true };
        var sessions = new CheckBox { Content = "Saved conversations (Hermes only)" };
        void SelectSource()
        {
            if (kind.SelectedIndex < 0) return;
            var selected = sourceTypes[kind.SelectedIndex].Kind;
            sessions.IsEnabled = selected == MigrationKind.Hermes;
            sessions.IsChecked = sessions.IsEnabled;
            settings.IsEnabled = selected is MigrationKind.Hermes or MigrationKind.OpenClaw;
            settings.IsChecked = settings.IsEnabled;
            identity.Content = selected switch
            {
                MigrationKind.ClaudeCode => "Global instructions (CLAUDE.md) as memory",
                MigrationKind.Codex or MigrationKind.Cursor => "Global instructions (AGENTS.md) as memory",
                _ => "Agent identity (SOUL.md)"
            };
            memory.IsEnabled = selected != MigrationKind.ClaudeCode;
            memory.IsChecked = memory.IsEnabled;
            memory.Content = selected switch
            {
                MigrationKind.Codex => "Markdown notes in memories",
                MigrationKind.Cursor => "Markdown rules in rules",
                _ => "Memory and user preferences"
            };
        }
        kind.SelectionChanged += (_, _) => SelectSource();
        SelectSource();
        options.Form.Children.Add(Ui.Label(source, "muted"));
        options.Form.Children.Add(Ui.Field("Source", kind));
        options.Form.Children.Add(Ui.Field("Name for the new native profile", name, "Existing profiles cannot be overwritten."));
        foreach (var item in new[] { settings, identity, memory, skills, sessions })
            options.Form.Children.Add(item);
        options.Form.Children.Add(Ui.Label(
            "Only import trusted profiles. Instructions can change model behavior, and history may include sensitive text. API keys, active services and scheduled jobs are excluded.", "muted"));
        MigrationPreview? preview = null;
        options.Save = async () =>
        {
            string target = name.Text?.Trim() ?? "";
            var parts = new MigrationOptions(settings.IsChecked == true, identity.IsChecked == true,
                memory.IsChecked == true, skills.IsChecked == true, sessions.IsChecked == true);
            if (kind.SelectedIndex < 0) throw new InvalidOperationException("Choose the type of agent to import.");
            var selected = sourceTypes[kind.SelectedIndex].Kind;
            preview = await Task.Run(() => AgentMigration.Preview(selected, source, root, target, parts, _lifetime.Token), _lifetime.Token);
        };
        if (!await options.OpenAsync(this, name, _lifetime.Token) || preview == null) return;
        var confirm = new Sheet("Review import", "Import profile", 650, 600);
        var form = confirm.Form.Children;
        var sourceName = sourceTypes.Single(item => item.Kind == preview.Kind).Name;
        form.Add(Ui.Label($"{sourceName}  →  {preview.ProfileName}", "section"));
        form.Add(Ui.Label(preview.SourceHome, "muted"));
        form.Add(Ui.Label(preview.DestinationHome, "muted"));
        form.Add(Ui.Label($"Provider   {preview.Provider ?? "Configure later"}\nModel   {preview.Model ?? "Choose later"}"));
        var identitySummary = preview.Instructions ? "Global instructions included in memory" :
            preview.Identity ? "Agent identity included" : "No agent identity";
        form.Add(Ui.Label($"{identitySummary}\n{preview.MemoryEntries} memory entries in {preview.MemoryFiles} files\n" +
            $"{preview.Skills} skill guides\n{preview.Sessions} sessions"));
        foreach (var warning in preview.Warnings) form.Add(Ui.Label(warning, "muted"));
        form.Add(Ui.Label("The source stays unchanged. Check the new agent’s settings before sending a message."));
        confirm.Save = async () =>
        {
            await Task.Run(() => HermesMigration.Import(preview, _lifetime.Token), _lifetime.Token);
        };
        if (!await confirm.OpenAsync(this, confirm.Cancel, _lifetime.Token)) return;
        RefreshHeader();
        if (await ConfirmAsync("Profile imported", $"Switch to “{preview.ProfileName}” now?", "Switch"))
            await SwitchProfileAsync(preview.ProfileName);
    }
}
