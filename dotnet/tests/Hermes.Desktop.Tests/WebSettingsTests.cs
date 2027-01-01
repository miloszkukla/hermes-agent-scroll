using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Web;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public Task ConfigureWebStoresValidatedRulesAndNeverReusesOneSearchProvidersKeyForAnother() =>
        WithWindowAsync(async (window, _) =>
        {
            var path = Path.Combine(window.Host.Profile.Home, "web.json");
            var editing = window.ConfigureWebAsync(window);
            var form = await ModalAsync(window);
            Frame(form, "web-disabled");
            CheckBox Toggle(string name) => form.GetVisualDescendants().OfType<CheckBox>().Single(box => box.Content as string == name);
            Assert.False(Toggle("Offer web tools in Ask mode").IsChecked);
            Toggle("Offer web tools in Ask mode").IsChecked = true;
            Toggle("Navigate links on public pages").IsChecked = true;
            var search = Assert.Single(form.GetVisualDescendants().OfType<ComboBox>());
            search.SelectedIndex = 1;
            var key = SetupInput(form, "Search key variable");
            key.Text = "MY_BRAVE_KEY";
            search.SelectedIndex = 2;
            Assert.Empty(key.Text!);
            key.Text = "MY_TAVILY_KEY";
            var domains = SetupInput(form, "Allowed domains");
            domains.Text = "https://example.org";
            Click(form.Accept);
            Assert.True(form.Error.IsVisible);
            Assert.False(File.Exists(path));
            domains.Text = "EXAMPLE.org, example.org\nexample.com";
            SetupInput(form, "Blocked domains").Text = "hidden.example.org";
            Click(form.Accept);
            await editing.WaitAsync(TimeSpan.FromSeconds(15), Token);
            var saved = WebConfiguration.Parse(await File.ReadAllTextAsync(path, Token));
            Assert.True(saved.BrowserEnabled);
            Assert.Equal("tavily", saved.SearchBackend);
            Assert.Equal("MY_TAVILY_KEY", saved.KeyVariable);
            Assert.Equal(["example.org", "example.com"], saved.AllowedDomains);
            Assert.True(saved.AllowsHost("public.example.org"));
            Assert.False(saved.AllowsHost("hidden.example.org"));
            Assert.False(saved.AllowsHost("unknown.example"));
            editing = window.ConfigureWebAsync(window);
            form = await ModalAsync(window);
            Frame(form, "web-settings");
            Assert.Equal("MY_TAVILY_KEY", SetupInput(form, "Search key variable").Text);
            await File.WriteAllTextAsync(path, "{}", Token);
            Click(form.Accept);
            Assert.True(form.Error.IsVisible);
            Assert.Equal("{}", await File.ReadAllTextAsync(path, Token));
            Click(form.Cancel);
            await editing;
            Assert.Empty(window.Host.Store.List());
        });

    [AvaloniaFact]
    public Task ExistingInvalidWebConfigurationIsOnlyEditableInTheJsonEditor() =>
        WithWindowAsync(async (window, _) =>
        {
            var path = Path.Combine(window.Host.Profile.Home, "web.json");
            await File.WriteAllTextAsync(path, "{", Token);
            var problem = await Assert.ThrowsAsync<InvalidDataException>(() => window.ConfigureWebAsync(window));
            Assert.Contains("Edit JSON", problem.Message);
            var pending = window.SettingsAsync(connections: true);
            var settings = await ModalAsync(window);
            Click(ButtonNamed(settings, "Edit JSON"));
            var raw = await ChildEditorAsync(settings, "Web search and extraction");
            SetupInput(raw, "JSON configuration").Text = """{"enabled":true}""";
            Click(raw.Accept);
            await UntilAsync(() => !raw.IsVisible, "Could not correct invalid settings.");
            Assert.True(WebConfiguration.Parse(await File.ReadAllTextAsync(path, Token)).Enabled);
            Click(settings.Cancel);
            await pending;
        });
}
