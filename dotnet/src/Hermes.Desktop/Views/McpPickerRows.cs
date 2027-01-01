using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Hermes.Mcp;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static void ShowMcpServers(Sheet picker, string profile, McpOverview inventory, bool groupEnabled,
        Action<McpServerInfo, bool> choose)
    {
        var rows = picker.Form.Children;
        rows.Add(Ui.Label($"Profile   {profile}   ·   {Ui.Quantity(inventory.Servers.Count, "server")}   ·   Offline list", "section"));
        rows.Add(Ui.Label("Approve a connection to inspect tools. Save separately for future turns.", "muted"));
        if (!inventory.Enabled) rows.Add(Ui.Label("MCP is off in this profile’s mcp.json."));
        if (!groupEnabled) rows.Add(Ui.Label("The MCP tool group is off. Review /toolsets before enabling it."));
        if (inventory.Servers.Count == 0) rows.Add(Ui.Label("No servers configured. Add a server to this profile’s mcp.json first."));

        foreach (var server in inventory.Servers)
        {
            string transport = server.Local ? "Local" : "HTTP";
            string policy = server.SelectedCount switch
            {
                null => "Existing filters",
                0 => "No tools selected",
                int count => $"{count} selected"
            };
            var details = new StackPanel { Spacing = 4 };
            details.Children.Add(Ui.Label(server.Name, "section"));
            details.Children.Add(Ui.Label($"{transport}  ·  {(server.Enabled ? "On" : "Off")}  ·  {policy}"));
            details.Children.Add(Ui.Label($"Resources {(server.Resources ? "on" : "off")}  ·  Prompts {(server.Prompts ? "on" : "off")}", "muted"));
            var actions = Ui.Row();
            actions.VerticalAlignment = VerticalAlignment.Center;
            if (inventory.Enabled && groupEnabled)
            {
                if (server.Enabled)
                {
                    var inspect = Ui.Button("Inspect tools", (_, _) => choose(server, true), "outline");
                    AutomationProperties.SetName(inspect, "Inspect tools for " + server.Name);
                    actions.Children.Add(inspect);
                }
                string action = server.Enabled ? "Disable" : "Enable";
                var change = Ui.Button(action, (_, _) => choose(server, false), server.Enabled ? "flat" : "outline");
                AutomationProperties.SetName(change, action + " " + server.Name);
                actions.Children.Add(change);
            }
            rows.Add(Ui.Columns(details, actions, "*,Auto"));
        }
    }

    private static void ShowMcpTools(Sheet picker, string profile, McpServerInfo server, McpToolList probe,
        Button submit, Action<IReadOnlyList<string>> save)
    {
        var rows = picker.Form.Children;
        rows.Clear();
        picker.Form.GetVisualAncestors().OfType<ScrollViewer>().First().Offset = default;
        picker.Cancel.Focus();
        rows.Add(Ui.Label(profile + "   /   " + server.Name, "section"));
        if (probe.Tools.Count == 0)
        {
            rows.Add(Ui.Label("Connection closed. No eligible tools were returned. No settings changed."));
            if (probe.Unavailable != 0) rows.Add(Ui.Label($"Unavailable selections   {probe.Unavailable}"));
            picker.Cancel.Content = "Close";
            return;
        }
        rows.Add(Ui.Label("Connection closed. Choose the exact names to allow on future turns. " +
            "Existing filters still apply. New tools stay off until selected.", "muted"));
        if (probe.Unavailable > 0) rows.Add(Ui.Label($"{probe.Unavailable} previously selected " +
            (probe.Unavailable == 1 ? "name is" : "names are") + " unavailable. Saving removes " +
            (probe.Unavailable == 1 ? "it." : "them.")));
        var empty = Ui.Label("Saving an empty selection allows no tools from this server.");
        rows.Add(empty);
        var choices = new Dictionary<string, CheckBox>(StringComparer.Ordinal);
        var list = new StackPanel { Spacing = 6 };
        foreach (var tool in probe.Tools)
        {
            var name = Ui.Label(tool.Name);
            name.FontFamily = Ui.Font("MonoFont");
            var label = new StackPanel { Spacing = 2, Children = { name } };
            if (tool.Requires != null) label.Children.Add(Ui.Label("Requires " + tool.Requires, "muted"));
            var box = new CheckBox { Content = label, IsChecked = tool.Selected, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(box, tool.Requires == null ? tool.Name : $"{tool.Name} requires {tool.Requires}");
            choices.Add(tool.Name, box);
            list.Children.Add(box);
        }
        rows.Add(list);

        // Dependencies are SDK list operations. Enabling one never silently selects its read/get counterpart.
        bool updating = false;
        void Refresh()
        {
            if (updating) return;
            updating = true;
            foreach (var tool in probe.Tools)
            {
                if (tool.Requires == null) continue;
                var box = choices[tool.Name];
                box.IsEnabled = choices[tool.Requires].IsChecked == true;
                if (!box.IsEnabled) box.IsChecked = false;
            }
            int count = choices.Values.Count(box => box.IsChecked == true);
            empty.IsVisible = count == 0;
            submit.Content = $"Review selection ({count}/{choices.Count})";
            updating = false;
        }

        Refresh();
        foreach (var box in choices.Values) box.IsCheckedChanged += (_, _) => Refresh();
        submit.Click += (_, _) =>
        {
            Refresh();
            save(probe.Tools.Where(tool => choices[tool.Name].IsChecked == true).Select(tool => tool.Name).ToArray());
        };
        submit.IsVisible = true;
    }
}
