using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;
using Hermes.Server;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static TextBox SetupInput(Sheet setup, string name) =>
        setup.GetVisualDescendants().OfType<TextBox>().Single(editor => editor.PlaceholderText == name);

    [AvaloniaFact]
    public Task SetupAHostedModelRequiresItsOwnCredentialsAndClearsThemWhenChangingDestination() =>
        WithWindowAsync(async (window, _) =>
        {
            var setting = window.ChooseModelAsync();
            var dialog = await ModalAsync(window);
            Click(ButtonNamed(dialog, "Hosted service"));
            Frame(dialog, "hosted-setup");
            var model = SetupInput(dialog, "Model ID");
            var key = SetupInput(dialog, "Temporary API key");
            var name = SetupInput(dialog, "Key variable");
            Assert.Equal("OPENROUTER_API_KEY", name.Text);
            Assert.Equal('●', key.PasswordChar);
            name.Text = "HERMES_TEST_" + Guid.NewGuid().ToString("N");
            model.Text = "cloud-model";
            Click(dialog.Accept);
            await UntilAsync(() => dialog.Error.IsVisible, "A missing provider key was accepted.");
            Assert.Equal("", window.Host.Settings.Model);
            key.Text = "temporary-fixture-key";
            Click(ButtonNamed(dialog, "Custom endpoint"));
            Assert.Empty(key.Text!);
            Assert.Empty(model.Text!);
            Assert.Empty(name.Text!);
            var endpoint = SetupInput(dialog, "Provider base URL");
            endpoint.Text = "https://example.invalid/v1";
            key.Text = "fixture-secret";
            endpoint.Text = "https://example.invalid/v2";
            Assert.Empty(key.Text!);
            Click(ButtonNamed(dialog, "Local server"));
            var servers = dialog.GetVisualDescendants().OfType<ComboBox>().Single(c => c.SelectedItem is ProviderPreset);
            servers.SelectedIndex = 1;
            model.Text = "installed-model";
            Click(dialog.Accept);
            await setting.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Equal("installed-model", window.CurrentChat.Model);
            Assert.Equal("http://localhost:1234/v1", window.Host.Settings.BaseUrl);
            Assert.Empty(window.Host.Settings.KeyVariable);
            Assert.Empty(window.Host.Store.List());
        }, host => host.Configure(host.Settings with { Model = "" }));

    [AvaloniaFact]
    public Task FirstRunCanRetryACatalogWithoutForwardingTheDraftOrSavingTheTemporaryKey() =>
        WithWindowAsync(async (window, _) =>
        {
            using var remote = new AgentHost(new Profile(window.Host.Profile.Root, "catalog"), _ => new FixtureProvider());
            remote.Configure(new Preferences { Model = "catalog-model" });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secret = Guid.NewGuid().ToString("N");
            var server = HermesApi.RunCoreAsync(remote, secret, 0, stop.Token, started: uri => ready.TrySetResult(uri));
            try
            {
                var origin = await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
                var chat = window.CurrentChat;
                chat.Draft = "Send only when I ask";
                var sending = window.SendAsync();
                var setup = await ModalAsync(window);
                Click(ButtonNamed(setup, "Custom endpoint"));
                SetupInput(setup, "Provider base URL").Text = new Uri(origin, "/v1").AbsoluteUri;
                var key = SetupInput(setup, "Temporary API key");
                key.Text = "wrong-token";
                Click(ButtonNamed(setup, "Load models"));
                await UntilAsync(() => setup.Error.IsVisible, "An incorrect key did not produce an actionable error.");
                Assert.Contains("refused access", setup.Error.Text);
                Assert.DoesNotContain("wrong-token", setup.Error.Text);
                key.Text = secret;
                Click(ButtonNamed(setup, "Load models"));
                var picker = await ChildEditorAsync(setup, "Choose model");
                Click(picker.Accept);
                await UntilAsync(() => setup.Accept.IsEnabled, "Could not apply the selected model.");
                Assert.Equal("hermes-agent", SetupInput(setup, "Model ID").Text);
                Click(setup.Accept);
                await sending.WaitAsync(TimeSpan.FromSeconds(15), Token);
                Assert.Equal("hermes-agent", chat.Model);
                Assert.Equal("Send only when I ask", chat.Draft);
                Assert.Null(chat.Id);
                Assert.Empty(remote.Store.List());
                Assert.Empty(window.Host.Store.List());
                Assert.DoesNotContain(secret, await File.ReadAllTextAsync(window.Host.Profile.SettingsPath, Token));
                await window.SendAsync();
                Assert.Single(window.Host.Store.List());
                Assert.Empty(chat.Draft);
            }
            finally
            {
                await stop.CancelAsync();
                await server.WaitAsync(TimeSpan.FromSeconds(25), Token);
            }
        }, host => host.Configure(host.Settings with { Model = "" }));
}
