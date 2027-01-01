using Avalonia.Controls;
using Hermes.Web;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task ConfigureWebAsync(Window owner)
    {
        var profile = _host.Profile;
        var file = new FileInfo(Path.Combine(profile.Home, "web.json"));
        if (file.LinkTarget != null || file.Exists && file.Length > 65_536)
            throw new IOException("Use an ordinary web.json file up to 64 KiB.");
        var previous = file.Exists ? await File.ReadAllTextAsync(file.FullName, _lifetime.Token) : null;
        WebConfiguration original;
        try { original = previous == null ? new() : WebConfiguration.Parse(previous); }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
        {
            throw new InvalidDataException("The saved web configuration is invalid. Use Edit JSON to correct it.", ex);
        }

        var dialog = new Sheet("Web search and extraction", "Save connection", 680, 744);
        var enabled = new CheckBox { Content = "Offer web tools in Ask mode", IsChecked = original.Enabled };
        var extraction = new CheckBox { Content = "Read text from public pages", IsChecked = original.ExtractBackend == "direct" };
        var browsing = new CheckBox { Content = "Navigate links on public pages", IsChecked = original.BrowserEnabled };
        var search = new ComboBox
        {
            ItemsSource = new[] { "No search", "Brave Search", "Tavily", "SearXNG" },
            SelectedIndex = original.SearchBackend switch { "brave-free" => 1, "tavily" => 2, "searxng" => 3, _ => 0 }
        };
        var key = Ui.Input(original.KeyVariable, "Search key variable");
        var keyField = Ui.Field("Key variable", key);
        var keyless = new CheckBox { Content = "Use Tavily without a key", IsChecked = original.Keyless };
        var address = Ui.Input(original.SearxngUrl, "SearXNG base URL");
        var addressField = Ui.Field("SearXNG server", address, "Use HTTPS or loopback HTTP. Leave blank to use SEARXNG_URL.");
        var searchHint = Ui.Label("", "muted");
        var allow = Ui.Input(string.Join("\n", original.AllowedDomains), "Allowed domains", 2);
        var block = Ui.Input(string.Join("\n", original.BlockedDomains), "Blocked domains", 2);
        var cache = new CheckBox { Content = "Cache results", IsChecked = original.CacheEnabled };
        var minutes = new NumericUpDown { Minimum = 1, Maximum = 1440, Value = original.CacheTtlMinutes };
        var timeout = new NumericUpDown { Minimum = 1, Maximum = 120, Value = original.Timeout };
        var limit = new NumericUpDown { Minimum = 2_000, Maximum = 90_000, Increment = 1_000, Value = original.ExtractCharLimit };
        var options = new StackPanel { Spacing = 10 };

        void SetOptions()
        {
            var backend = search.SelectedIndex;
            options.IsEnabled = enabled.IsChecked == true;
            addressField.IsVisible = backend == 3;
            keyless.IsVisible = backend == 2;
            keyField.IsVisible = backend == 1 || backend == 2 && keyless.IsChecked != true;
            searchHint.IsVisible = keyField.IsVisible;
            searchHint.Text = backend == 1 ? "Leave blank to use BRAVE_SEARCH_API_KEY. Enter only the variable name." :
                "Leave blank to use TAVILY_API_KEY. Enter only the variable name.";
            minutes.IsEnabled = cache.IsChecked == true;
        }

        enabled.IsCheckedChanged += (_, _) => SetOptions();
        keyless.IsCheckedChanged += (_, _) => SetOptions();
        cache.IsCheckedChanged += (_, _) => SetOptions();
        search.SelectionChanged += (_, _) =>
        {
            key.Text = "";
            keyless.IsChecked = false;
            SetOptions();
        };
        SetOptions();
        dialog.Form.Children.Add(enabled);
        dialog.Form.Children.Add(Ui.Label("Review each search or page request before it leaves this device. Saved changes apply to the next interactive turn.", "muted"));
        options.Children.Add(Ui.Columns(Ui.Field("Search provider", search), keyField));
        options.Children.Add(searchHint);
        options.Children.Add(keyless);
        options.Children.Add(addressField);
        options.Children.Add(extraction);
        options.Children.Add(browsing);
        options.Children.Add(Ui.Columns(Ui.Field("Allow only", allow), Ui.Field("Block", block)));
        options.Children.Add(Ui.Label("List domains such as example.org. Rules also apply to subdomains. A block always wins.", "muted"));
        options.Children.Add(Ui.Columns(Ui.Field("Timeout in seconds", timeout), Ui.Field("Text limit in characters", limit)));
        options.Children.Add(Ui.Columns(cache, Ui.Field("Cache lifetime in minutes", minutes)));
        dialog.Form.Children.Add(options);

        static string[] Domains(string? text) => (text ?? "").ToLowerInvariant()
            .Split([' ', ',', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToArray();

        dialog.Save = () =>
        {
            var settings = original with
            {
                Enabled = enabled.IsChecked == true,
                BrowserEnabled = browsing.IsChecked == true,
                SearchBackend = search.SelectedIndex switch { 1 => "brave-free", 2 => "tavily", 3 => "searxng", _ => "none" },
                ExtractBackend = extraction.IsChecked == true ? "direct" : "none",
                KeyVariable = keyField.IsVisible && !string.IsNullOrWhiteSpace(key.Text) ? key.Text.Trim() : null,
                Keyless = search.SelectedIndex == 2 && keyless.IsChecked == true,
                SearxngUrl = search.SelectedIndex == 3 && !string.IsNullOrWhiteSpace(address.Text) ? address.Text.Trim() : null,
                Timeout = (int)(timeout.Value ?? original.Timeout),
                ExtractCharLimit = (int)(limit.Value ?? original.ExtractCharLimit),
                CacheEnabled = cache.IsChecked == true,
                CacheTtlMinutes = (int)(minutes.Value ?? original.CacheTtlMinutes),
                AllowedDomains = Domains(allow.Text), BlockedDomains = Domains(block.Text)
            };
            profile.SaveConnection("web.json", settings.ToJson(), previous);
            return Task.CompletedTask;
        };
        await dialog.OpenAsync(owner, enabled, _lifetime.Token);
    }
}
