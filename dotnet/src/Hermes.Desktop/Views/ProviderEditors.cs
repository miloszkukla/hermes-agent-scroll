using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Hermes.A2A;
using Hermes.Application;
using Hermes.Mcp;
using Hermes.Runtime;
using Hermes.Web;

namespace Hermes.Desktop.Views;

internal sealed class SubagentEditor
{
    private readonly CheckBox _separate;
    private readonly ComboBox _protocol;
    private readonly TextBox _address;
    private readonly TextBox _model;
    private readonly TextBox _variable;
    private readonly NumericUpDown _count;
    private readonly NumericUpDown _rounds;
    private readonly NumericUpDown _context;
    private readonly NumericUpDown _output;

    public StackPanel Form { get; } = new() { Spacing = 16, Margin = new(0, 10, 0, 0) };
    public int Limit => (int)(_count.Value ?? 4);
    public int Iterations => (int)(_rounds.Value ?? 10);
    public SubagentRoute? Route => _separate.IsChecked != true ? null : new(
        (ProviderKind)_protocol.SelectedItem!, _address.Text?.Trim().TrimEnd('/') ?? "",
        _model.Text?.Trim() ?? "", _variable.Text?.Trim() ?? "",
        (int)(_context.Value ?? 64000), (int)(_output.Value ?? 4096));

    public SubagentEditor(Preferences preferences)
    {
        var route = preferences.Subagents?.Settings() ?? preferences;
        _count = new NumericUpDown { Minimum = 0, Maximum = 8, Increment = 1, Value = preferences.SubagentLimit };
        _rounds = new NumericUpDown { Minimum = 1, Maximum = 100, Increment = 1, Value = preferences.SubagentIterations };
        _context = new NumericUpDown { Minimum = 4096, Maximum = 10000000, Increment = 1024, Value = route.ContextWindow };
        _output = new NumericUpDown { Minimum = 1, Maximum = 1000000, Increment = 512, Value = route.OutputTokens };
        _separate = new CheckBox { Content = "Use a separate provider or model", IsChecked = preferences.Subagents != null };
        _protocol = new ComboBox { ItemsSource = Enum.GetValues<ProviderKind>(), SelectedItem = route.Protocol };
        _address = Ui.Input(route.BaseUrl, "Subagent base URL");
        _model = Ui.Input(route.Model, "Subagent model ID");
        _variable = Ui.Input(route.KeyVariable, "Name of environment variable");
        var presets = new ComboBox
        {
            ItemsSource = ProviderPreset.All.Select(p => p.Name).Append("Custom endpoint").ToArray(),
            SelectedIndex = ProviderPreset.All.ToList().FindIndex(p => p.BaseUrl == route.BaseUrl)
        };
        if (presets.SelectedIndex < 0) presets.SelectedIndex = ProviderPreset.All.Count;
        _address.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            _variable.Text = "";
            if (!ProviderPreset.All.Any(p => p.Name == presets.SelectedItem as string && p.BaseUrl == _address.Text))
                presets.SelectedIndex = ProviderPreset.All.Count;
        };
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedIndex < 0 || presets.SelectedIndex >= ProviderPreset.All.Count) return;
            var preset = ProviderPreset.All[presets.SelectedIndex];
            _address.Text = preset.BaseUrl;
            _variable.Text = preset.KeyVariable;
            _model.Text = "";
            _protocol.SelectedItem = preset.Kind;
        };
        var alternate = new StackPanel
        {
            IsVisible = _separate.IsChecked == true,
            Spacing = 14,
            Children =
            {
                Ui.Columns(Ui.Field("Provider", presets), Ui.Field("API protocol", _protocol)),
                Ui.Field("Base URL", _address),
                Ui.Columns(Ui.Field("Model", _model), Ui.Field("Key variable", _variable)),
                Ui.Columns(Ui.Field("Context window", _context), Ui.Field("Response tokens", _output)),
                Ui.Label("A separate route uses its own key variable. The parent’s temporary key stays with the parent.", "muted")
            }
        };
        _separate.IsCheckedChanged += (_, _) => alternate.IsVisible = _separate.IsChecked == true;
        Form.Children.Add(Ui.Label(
            "Each subagent sees the task you approve and can read the selected project. Subagent calls share the conversation’s usage totals. Set the limit to zero to disable delegation.", "muted"));
        Form.Children.Add(Ui.Columns(Ui.Field("Maximum simultaneous tasks", _count), Ui.Field("Tool rounds per task", _rounds)));
        Form.Children.Add(_separate);
        Form.Children.Add(alternate);
    }
}

public sealed partial class MainWindow
{
    private StackPanel ConnectionSettings(Sheet owner)
    {
        var form = new StackPanel { Spacing = 14, Margin = new(0, 10, 0, 0) };
        form.Children.Add(Ui.Label("Optional tools", "section"));
        form.Children.Add(Ui.Label(
            "Hermes asks before using a server, reading a page or contacting another agent. These connections are available to this profile in interactive Ask mode.", "muted"));
        foreach (var (name, file) in new[]
        {
            ("Web search and extraction", "web.json"), ("MCP servers", "mcp.json"), ("Peer agents (A2A)", "a2a.json")
        })
        {
            var configure = Ui.Button("Configure", async (_, _) =>
            {
                try
                {
                    if (file == "web.json") await ConfigureWebAsync(owner);
                    else await ConnectionEditorAsync(owner, name, file);
                }
                catch (Exception ex) { owner.Fail(ex); }
            });
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(Ui.Label(name, "section"));
            panel.Children.Add(Ui.Label(file, "signal"));
            if (file == "web.json")
            {
                var raw = Ui.Button("Edit JSON", async (_, _) =>
                {
                    try { await ConnectionEditorAsync(owner, name, file); }
                    catch (Exception ex) { owner.Fail(ex); }
                }, "flat");
                form.Children.Add(Ui.Columns(panel, Ui.Row(raw, configure), "*,Auto"));
            }
            else form.Children.Add(Ui.Columns(panel, configure, "*,Auto"));
        }
        form.Children.Add(new Separator());
        form.Children.Add(Ui.Label("Active agent folder", "section"));
        form.Children.Add(new SelectableTextBlock { Text = _host.Profile.Home, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.Font("MonoFont") });
        form.Children.Add(Ui.Label(
            "Use the plug icon in the main window to connect to an installed Hermes agent or a native server. Use Agents to import a profile.", "muted"));
        return form;
    }

    private async Task ConnectionEditorAsync(Window owner, string name, string file)
    {
        var profile = _host.Profile;
        var path = Path.Combine(profile.Home, file);
        bool mcp = file == "mcp.json", peers = file == "a2a.json", prices = file == "pricing.json";
        var maximum = mcp || prices ? 256 * 1024 : 64 * 1024;
        var info = new FileInfo(path);
        if (info.LinkTarget != null || info.Exists && info.Length > maximum)
            throw new InvalidDataException("This configuration is too large or links to another file.");
        var previous = info.Exists ? await File.ReadAllTextAsync(path, _lifetime.Token) : null;
        var initial = previous ?? (prices ? """{"models": {}}""" : peers ? """{"peers": []}""" : mcp
            ? """
              {
                "enabled": false,
                "mcp_servers": {}
              }
              """
            : """
              {
                "enabled": false,
                "search_backend": "none",
                "browser_enabled": false,
                "extract_backend": "direct"
              }
              """);
        var dialog = new Sheet(name, prices ? "Save prices" : "Save connection", 690, 710);
        var content = Ui.Input(initial, "JSON configuration", 13);
        content.FontFamily = Ui.Font("MonoFont");
        content.FontSize = 13;
        dialog.Form.Children.Add(Ui.Label(prices
            ? "Enter your own USD prices per million tokens by exact model ID. Omit a rate to leave that category unpriced. Set a rate to zero only when it is free."
            : peers
            ? "Add only agents you trust. Approved tasks and conversation context may be shared with those agents and their providers. Use a separate token variable for each peer."
            : mcp
            ? "Only add servers you trust. Use an executable and argument list, or an HTTPS endpoint. Use environment references for credentials. Local processes run with your account’s privileges."
            : "Set enabled to true to allow public page reads. For search, use tavily with TAVILY_API_KEY, brave-free with BRAVE_SEARCH_API_KEY, or searxng with SEARXNG_URL.", "muted"));
        dialog.Form.Children.Add(Ui.Field(file, content, prices
            ? "Saving immediately updates local estimates for all dates. No data leaves this device."
            : "Saving updates this connection immediately. Changes take effect on the next interactive turn."));
        if (mcp)
            dialog.Form.Children.Add(Ui.Label(
                """To offer a server’s resources and prompts, add "tools":{"resources":true,"prompts":true} to that server. Each request still needs approval.""", "muted"));
        if (prices)
        {
            var example = Ui.Label("""
                Example with fictional rates

                {
                  "models": {
                    "your-model-id": { "input": 1, "output": 3, "cache_read": 0.25 }
                  }
                }
                """, "muted");
            example.FontFamily = Ui.Font("MonoFont");
            dialog.Form.Children.Add(example);
        }
        if (peers)
        {
            var example = Ui.Label("""
                Example entry inside peers

                {
                  "name": "researcher",
                  "url": "https://agent.example.org",
                  "tokenVariable": "RESEARCH_PEER_TOKEN",
                  "capabilities": ["research"]
                }
                """, "muted");
            example.FontFamily = Ui.Font("MonoFont");
            dialog.Form.Children.Add(example);
        }
        if (mcp)
        {
            var example = Ui.Label("""
                Example entry inside mcp_servers

                "catalog": {
                  "url": "https://catalog.example.org/mcp",
                  "headers": { "Authorization": "Bearer ${CATALOG_TOKEN}" }
                }
                """, "muted");
            example.FontFamily = Ui.Font("MonoFont");
            dialog.Form.Children.Add(example);
        }
        dialog.Save = () =>
        {
            var json = content.Text ?? "";
            if (Encoding.UTF8.GetByteCount(json) > maximum) throw new InvalidDataException("Connection settings are too large.");
            if (prices) UsagePricing.Validate(json);
            else if (peers) A2aTools.Validate(json);
            else if (mcp) McpSession.ValidateConfiguration(json);
            else WebTools.ValidateConfiguration(json);
            profile.SaveConnection(file, json, previous);
            return Task.CompletedTask;
        };
        await dialog.OpenAsync(owner, content, _lifetime.Token);
    }
}
