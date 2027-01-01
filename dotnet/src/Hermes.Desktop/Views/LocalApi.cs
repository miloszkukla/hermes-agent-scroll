using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hermes.Server;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private DesktopApi? _desktopApi;
    private bool _apiPanelOpen;
    internal DesktopApi? Api => _desktopApi;
    private void LocalApi(object? sender, RoutedEventArgs e) => Run(LocalApiAsync);

    private void RequireStoppedApi()
    {
        if (_desktopApi?.IsRunning == true)
            throw new InvalidOperationException("Stop the local API before changing agent settings or connections. Use API ON in the status bar.");
    }

    private async Task DisposeApiAsync()
    {
        if (_desktopApi == null) return;
        var api = _desktopApi;
        _desktopApi = null;
        ApiIndicator.IsVisible = false;
        try { await api.DisposeAsync(); }
        catch (Exception ex) { Console.Error.WriteLine(Ui.Error(ex)); }
    }

    private async Task ObserveApiAsync(DesktopApi api, Task completion)
    {
        try { await completion; }
        catch (Exception ex)
        {
            if (!_closing && api == _desktopApi && api.Completion == completion)
                _current.Warning = "Local API stopped. " + Ui.Error(ex);
        }
        finally
        {
            if (api == _desktopApi && api.Completion == completion)
                ApiIndicator.IsVisible = false;
        }
    }

    internal async Task LocalApiAsync()
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to manage its local API.");
        if (_apiPanelOpen || _closing) return;
        _apiPanelOpen = true;
        try
        {
            var host = _host;
            var token = _lifetime.Token;
            var api = _desktopApi ??= new DesktopApi(host);
            if (!api.IsRunning) api.Reload();
            var sheet = new Sheet("Local API and webhooks", null, 760, 740);
            bool busy = false;
            Button Action(string title, Func<Task> command, string style = "outline")
            {
                var button = Ui.Button(title, (_, _) => { }, style);
                button.Click += async (_, _) =>
                {
                    if (busy || !sheet.IsVisible || host != _host) return;
                    busy = true;
                    button.IsEnabled = false;
                    sheet.Error.IsVisible = false;
                    try
                    {
                        await command();
                        if (sheet.IsVisible && !token.IsCancellationRequested) Render();
                    }
                    catch (Exception ex) { if (sheet.IsVisible) sheet.Fail(ex); }
                    finally
                    {
                        busy = false;
                        button.IsEnabled = true;
                    }
                };
                return button;
            }

            async Task Start()
            {
                var settings = api.Settings;
                var profile = host.Settings;
                api.Validate(settings, checkEnvironment: true);
                int jobs = api.CountApiJobs();
                var enabled = settings.Routes.Where(r => r.Enabled).Select(r => r.Name).ToArray();
                var review = new Sheet("Start the local API?", "Start API", 620, 535);
                var form = review.Form.Children;
                form.Add(Ui.Label(host.Profile.Name + "    //    " + profile.Model, "section"));
                form.Add(Ui.Label(profile.BaseUrl, "muted"));
                string port = settings.Port == 0 ? "an available port" : "port " + settings.Port;
                form.Add(Ui.Label($"Listen on 127.0.0.1 using {port}. Anyone with the key in {settings.KeyEnv} can use this model and manage this profile’s API sessions and jobs."));
                form.Add(Ui.Label(enabled.Length == 0 ? "No incoming webhooks enabled." :
                    "Enabled webhook routes · " + string.Join(", ", enabled), "section"));
                form.Add(Ui.Label($"{jobs:N0} active API jobs. Due jobs can run when you start the listener. Incoming requests and jobs can incur model charges."));
                form.Add(Ui.Label("The API has no access to your existing private chats or project tools. Keep this port local and protect the bearer key. Closing Hermes stops the listener.", "muted"));
                if (!await review.OpenAsync(sheet, review.Cancel, token)) return;
                if (!sheet.IsVisible || host != _host || token.IsCancellationRequested) return;
                if (host.Settings with { LastSession = profile.LastSession } != profile || jobs != api.CountApiJobs())
                    throw new InvalidOperationException("The selected model or API jobs changed. Review the listener again.");
                var address = await api.StartAsync(token);
                if (host != _host || token.IsCancellationRequested) return;
                ApiIndicator.IsVisible = api.IsRunning;
                ToolTip.SetTip(ApiIndicator, $"Local API at {address} · Manage API and webhooks");
                _ = ObserveApiAsync(api, api.Completion);
            }

            async Task EditEndpoint()
            {
                var settings = api.Settings;
                var editor = new Sheet("API endpoint", "Save endpoint", 540, 420);
                var port = ApiNumber(0, 65535, settings.Port);
                var variable = Ui.Input(settings.KeyEnv, "Bearer variable name");
                editor.Form.Children.Add(Ui.Label("Only local connections to 127.0.0.1 are accepted.", "muted"));
                editor.Form.Children.Add(Ui.Field("Port", port, "Enter 0 for an available port selected at startup."));
                editor.Form.Children.Add(Ui.Field("API key variable", variable,
                    "Use the name of a dedicated environment variable available to this process. Never paste the credential here."));
                editor.Save = () =>
                {
                    api.Save(settings with { Port = ApiValue(port), KeyEnv = variable.Text?.Trim() ?? "" });
                    return Task.CompletedTask;
                };
                await editor.OpenAsync(sheet, port, token);
            }

            void Render()
            {
                var form = sheet.Form.Children;
                form.Clear();
                var settings = api.Settings;
                bool running = api.IsRunning;
                var tag = Ui.Label(running ? "LISTENING ON THIS DEVICE" : "STOPPED", "signal");
                if (running) tag.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Success"));
                form.Add(Ui.Columns(tag, Ui.Label(host.Profile.Name, "section"), "*,Auto"));
                string address = api.Address?.AbsoluteUri.TrimEnd('/') ??
                    (settings.Port == 0 ? "127.0.0.1   ·   automatic port" : $"http://127.0.0.1:{settings.Port}");
                var endpoint = Ui.Label(address);
                endpoint.FontSize = 19;
                endpoint.FontWeight = FontWeight.SemiBold;
                var primary = running ? Action("Stop API", api.StopAsync, "outline") : Action("Review start", Start, "primary");
                form.Add(Ui.Columns(endpoint, primary, "*,Auto"));
                form.Add(Ui.Label($"Bearer variable   ·   {settings.KeyEnv}\nModel   ·   " +
                    (string.IsNullOrWhiteSpace(host.Settings.Model) ? "Choose a model in Settings" : host.Settings.Model), "muted"));
                if (running)
                {
                    var copyApi = Ui.Button("Copy API base URL", (s, _) => Run(() => Ui.CopyAsync((Button)s!, address + "/v1")), "outline");
                    form.Add(Ui.Row(copyApi));
                    form.Add(Ui.Label("Use the model name hermes-agent and your API key. The server stays on when you close this panel. Stop the API to edit settings.", "muted"));
                }
                else
                {
                    form.Add(Ui.Row(Action("Edit endpoint", EditEndpoint),
                        Action("Reload settings", () => { api.Reload(); return Task.CompletedTask; }, "flat")));
                    form.Add(Ui.Label("Start explicitly to accept local API requests and signed events. Store secrets in environment variables before launching Hermes. This panel saves variable names only.", "muted"));
                }
                form.Add(new Separator());
                var heading = Ui.Label("Incoming webhooks", "display");
                heading.FontSize = 22;
                if (running) form.Add(heading);
                else form.Add(Ui.Columns(heading, Action("Add route", () => EditWebhookAsync(sheet, api, null, token)), "*,Auto"));
                if (settings.Routes.Count == 0)
                    form.Add(Ui.Label("No routes yet. Add one to turn an authenticated event into a chat-only task.", "muted"));
                foreach (var route in settings.Routes)
                {
                    var header = new StackPanel { Spacing = 5 };
                    var label = Ui.Label(route.Enabled ? "ENABLED" : "DISABLED", "signal");
                    if (route.Enabled) label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Success"));
                    header.Children.Add(Ui.Columns(Ui.Label("/webhooks/" + route.Name, "section"), label, "*,Auto"));
                    string events = route.Events is { Length: > 0 } ? string.Join(", ", route.Events) : "All events";
                    var description = Ui.Label($"{route.Signature}   ·   {route.SecretEnv}   ·   {events}", "muted");
                    description.MaxLines = 2;
                    header.Children.Add(description);
                    if (running)
                    {
                        if (route.Enabled)
                            header.Children.Add(Ui.Button("Copy webhook URL", (s, _) => Run(() =>
                                Ui.CopyAsync((Button)s!, address + "/webhooks/" + route.Name)), "outline"));
                    }
                    else
                    {
                        var toggle = Action(route.Enabled ? "Disable" : "Enable", () =>
                        {
                            api.SetEnabled(route.Name, !route.Enabled);
                            return Task.CompletedTask;
                        });
                        var edit = Action("Edit", () => EditWebhookAsync(sheet, api, route, token));
                        var remove = Action("Delete", async () =>
                        {
                            var confirm = new Sheet("Delete webhook?", "Delete route", 480, 235);
                            confirm.Form.Children.Add(Ui.Label($"Remove the saved /webhooks/{route.Name} route from this profile?"));
                            if (await confirm.OpenAsync(sheet, confirm.Cancel, token)) api.Delete(route.Name);
                        }, "danger");
                        header.Children.Add(Ui.Row(edit, toggle, remove));
                    }
                    var card = new Border { CornerRadius = new(8), Padding = new(14), Child = header };
                    card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
                    form.Add(card);
                }
            }

            Render();
            await sheet.OpenAsync(this, token: token);
        }
        finally { _apiPanelOpen = false; }
    }

    private static NumericUpDown ApiNumber(int minimum, int maximum, int value) => new()
    {
        Minimum = minimum, Maximum = maximum, Value = value, Increment = 1, FormatString = "0"
    };

    private static int ApiValue(NumericUpDown box)
    {
        if (box.Value is not { } value || value != Math.Truncate(value) || value < box.Minimum || value > box.Maximum)
            throw new ArgumentException($"Choose a whole number from {box.Minimum} to {box.Maximum}.");
        return (int)value;
    }
}
