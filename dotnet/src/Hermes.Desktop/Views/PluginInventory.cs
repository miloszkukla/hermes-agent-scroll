using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Hermes.Application;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task PluginsAsync(AgentHost host, Func<bool> current, CancellationToken token)
    {
        string? source = null;
        while (current())
        {
            var inventory = await Task.Run(() => host.InspectPlugins(source, token), token);
            if (!current()) return;
            var sheet = new Sheet("Installed plugins", null, 670, 590);
            string home = inventory.External ? "Selected Hermes home" : "This profile   ·   " + host.Profile.Name;
            sheet.Form.Children.Add(Ui.Columns(Ui.Label(home, "section"),
                Ui.Label(Ui.Quantity(inventory.Plugins.Count, "manifest"), "muted"), "*,Auto"));
            sheet.Form.Children.Add(Ui.Label(inventory.RuntimeNotice, "muted"));
            bool choose = false;
            sheet.Form.Children.Add(Ui.Button(inventory.External ? "Return to this profile" : "Inspect another Hermes home…",
                (_, _) => { choose = true; sheet.Close(); }, "outline"));
            foreach (string warning in inventory.Warnings)
                sheet.Form.Children.Add(Ui.Label(warning, "muted"));
            if (inventory.Plugins.Count == 0)
                sheet.Form.Children.Add(Ui.Label("No plugin manifests found in this home."));
            else
            {
                var filter = Ui.Input(placeholder: "Filter by plugin name");
                var items = new StackPanel { Spacing = 12 };
                void Refresh()
                {
                    items.Children.Clear();
                    string query = filter.Text?.Trim() ?? "";
                    foreach (var plugin in inventory.Plugins)
                    {
                        if (!plugin.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                        var name = Ui.Label(plugin.Name);
                        string version = plugin.Version ?? "Unknown";
                        items.Children.Add(Ui.Columns(name,
                            Ui.Columns(Ui.Label(version, "muted"), Ui.Label(plugin.Status), "*,1.5*"), "*,1.2*"));
                    }
                    if (items.Children.Count == 0) items.Children.Add(Ui.Label("No matching plugins.", "muted"));
                }
                filter.TextChanged += (_, _) => Refresh();
                Refresh();
                sheet.Form.Children.Add(filter);
                sheet.Form.Children.Add(Ui.Columns(Ui.Label("PLUGIN", "section"),
                    Ui.Columns(Ui.Label("VERSION", "section"), Ui.Label("PYTHON STATUS", "section"), "*,1.5*"), "*,1.2*"));
                sheet.Form.Children.Add(items);
            }
            await sheet.OpenAsync(this, sheet.Cancel, token);
            if (!choose || !current()) return;
            if (inventory.External) source = null;
            else
            {
                var selected = await StorageProvider.OpenFolderPickerAsync(new()
                {
                    Title = "Choose a Hermes home to inspect its plugin manifests", AllowMultiple = false
                });
                source = selected.FirstOrDefault()?.TryGetLocalPath();
            }
        }
    }
}
