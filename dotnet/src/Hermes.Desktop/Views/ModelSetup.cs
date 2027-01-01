using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Portal;
using Hermes.Runtime;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task SetUpModelAsync()
    {
        RequireStoppedApi();
        if (_settingsOpen) return;
        _settingsOpen = true;
        bool advanced = false;
        bool file = false;
        bool codex = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var key = Ui.Input(null, "Temporary API key");
        key.PasswordChar = '●';
        try
        {
            var original = _host.Settings;
            var sheet = new Sheet("Set up a model", "Use model", 660, 614)
            {
                Height = double.NaN, SizeToContent = SizeToContent.Height
            };
            sheet.Form.Spacing = 14;
            var introduction = Ui.Label("Choose where Hermes will send your messages. You can change this later in Settings.", "muted");
            var choices = new Grid { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 8 };
            var provider = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            var presetField = Ui.Field("Provider", provider);
            var custom = Ui.Input(original.BaseUrl, "Provider base URL");
            var protocol = new ComboBox { ItemsSource = Enum.GetValues<ProviderKind>(), SelectedItem = original.Protocol };
            var customField = Ui.Columns(Ui.Field("Endpoint", custom), Ui.Field("Protocol", protocol), "*,172");
            var address = Ui.Label("", "muted");
            var variable = Ui.Input(original.KeyVariable, "Key variable");
            var credentials = Ui.Field("Credentials", Ui.Columns(variable, key),
                "Set the named environment variable or enter an API key for this app session. Hermes saves only the variable name.");
            var model = Ui.Input(original.Model, "Model ID");
            var hint = Ui.Label("", "muted");
            bool loading = false, choosing = false, forget = false;
            var setup = new StackPanel { Spacing = 12 };
            var openFile = Ui.Button(LocalModelAction, (_, _) => { file = true; sheet.Close(false); }, "outline");
            var presets = ProviderPreset.All.ToArray();
            var local = presets.Where(p => new Uri(p.BaseUrl).IsLoopback).ToArray();
            var online = presets.Except(local).ToArray();
            var current = presets.FirstOrDefault(p => p.BaseUrl == original.BaseUrl && p.Kind == original.Protocol);
            int mode = -1;
            var portal = PortalOptions(sheet, custom, () =>
            {
                SelectMode(1, online.First(p => p.BaseUrl == NousPortal.InferenceBaseUrl));
                key.Text = variable.Text = "";
                forget = true;
                hint.Text = "Signed in. Load the models available to your Nous account.";
            });

            void SetAddress(ProviderPreset? preset, bool initial = false)
            {
                choosing = true;
                try
                {
                    if (!initial)
                    {
                        model.Text = key.Text = "";
                        variable.Text = preset?.KeyVariable ?? "";
                        custom.Text = preset?.BaseUrl ?? "";
                        protocol.SelectedItem = preset?.Kind ?? ProviderKind.ChatCompletions;
                        forget = true;
                    }
                    address.Text = custom.Text;
                    hint.Text = mode switch
                    {
                        0 => $"Start {preset!.Name} and load a model on this device. Choose Load models to see what’s available.",
                        1 => "This provider may charge for usage. Loading the catalog sends no conversation content.",
                        _ => "Enter an HTTPS endpoint or a loopback HTTP address, including the API path. Check this address before adding credentials."
                    };
                    sheet.Error.IsVisible = false;
                }
                finally { choosing = false; }
            }

            void SelectMode(int index, ProviderPreset? preset = null, bool initial = false)
            {
                if (loading || mode == index && preset == null) return;
                mode = index;
                for (int i = 0; i < choices.Children.Count; i++)
                    choices.Children[i].Classes.Set("selected", i == mode);
                presetField.IsVisible = address.IsVisible = mode != 2;
                customField.IsVisible = mode == 2;
                openFile.IsVisible = mode == 0;
                credentials.IsVisible = mode != 0 || initial && original.KeyVariable.Length != 0;
                var group = mode == 0 ? local : online;
                choosing = true;
                provider.ItemsSource = group;
                provider.SelectedItem = mode == 2 ? null : preset ?? group[0];
                SetAddress(provider.SelectedItem as ProviderPreset, initial);
            }

            foreach (string title in new[] { "Local server", "Hosted service", "Custom endpoint" })
            {
                int index = choices.Children.Count;
                var button = Ui.Button(title, (_, _) => SelectMode(index), "flat");
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.Padding = new Thickness(5, 9);
                Grid.SetColumn(button, index);
                choices.Children.Add(button);
            }
            provider.SelectionChanged += (_, _) =>
            {
                if (!choosing && provider.SelectedItem is ProviderPreset preset) SetAddress(preset);
            };
            custom.PropertyChanged += (_, e) =>
            {
                if (e.Property != TextBox.TextProperty || choosing || mode != 2) return;
                key.Text = variable.Text = model.Text = "";
                forget = true;
                sheet.Error.IsVisible = false;
            };
            protocol.SelectionChanged += (_, _) =>
            {
                if (choosing || mode != 2) return;
                model.Text = "";
                key.Text = "";
                forget = true;
            };
            SelectMode(current == null ? 2 : local.Contains(current) ? 0 : 1, current, initial: true);

            Preferences Values() => original with
            {
                BaseUrl = custom.Text?.Trim().TrimEnd('/') ?? "", Model = model.Text?.Trim() ?? "",
                Protocol = (ProviderKind)protocol.SelectedItem!, KeyVariable = variable.Text?.Trim() ?? ""
            };

            string? Temporary() => string.IsNullOrWhiteSpace(key.Text) ? forget ? "" : null : key.Text.Trim();

            var load = Ui.Button("Load models", async (sender, _) =>
            {
                if (loading) return;
                var button = (Button)sender!;
                loading = true;
                setup.IsEnabled = sheet.Accept.IsEnabled = false;
                button.Content = "Loading…";
                sheet.Error.IsVisible = false;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var items = await _host.ModelsAsync(Values(), Temporary(), timeout.Token);
                    if (!sheet.IsVisible || lifetime.IsCancellationRequested) return;
                    if (items.Count == 0) throw new InvalidOperationException(mode == 0
                        ? "No local models were returned. Install or load a model in your server and retry."
                        : "The provider returned no models. Check your account or enter a model ID manually.");
                    if (await PickAsync(sheet, "Choose model", items) is { } selected)
                    {
                        model.Text = selected;
                        hint.Text = "The endpoint listed this model. Use model saves the selection without sending a message.";
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException)
                {
                    if (sheet.IsVisible && !lifetime.IsCancellationRequested)
                        sheet.Fail(new InvalidOperationException(ModelListError(ex, mode == 0)));
                }
                catch (Exception ex) { if (sheet.IsVisible) sheet.Fail(ex); }
                finally
                {
                    loading = false;
                    button.Content = "Load models";
                    setup.IsEnabled = sheet.Accept.IsEnabled = true;
                }
            }, "outline");
            setup.Children.Add(choices);
            setup.Children.Add(presetField);
            setup.Children.Add(customField);
            setup.Children.Add(address);
            setup.Children.Add(portal);
            setup.Children.Add(credentials);
            setup.Children.Add(Ui.Field("Model", Ui.Columns(model, load, "*,Auto")));
            setup.Children.Add(hint);
            setup.Children.Add(openFile);
            if (_gateway == null)
                setup.Children.Add(Ui.Button(CodexAction, (_, _) => { codex = true; sheet.Close(false); }, "outline"));
            sheet.Form.Children.Add(introduction);
            sheet.Form.Children.Add(setup);
            sheet.Actions.Children.Insert(0, Ui.Button("All settings", (_, _) => { advanced = true; sheet.Close(false); }, "flat"));
            sheet.Save = () =>
            {
                if (loading) throw new InvalidOperationException("Wait for the model list to finish loading.");
                var next = Values();
                var temporary = Temporary();
                _host.ValidateSetup(next, temporary);
                ApplyPreferences(original, next, temporary);
                return Task.CompletedTask;
            };
            await sheet.OpenAsync(this, mode == 2 ? custom : provider, lifetime.Token);
        }
        finally
        {
            lifetime.Cancel();
            key.Text = "";
            _settingsOpen = false;
        }
        if (advanced && !_closing) await SettingsAsync();
        if (file && !_closing) await ManageLocalModelAsync();
        if (codex && !_closing) await ManageCodexAsync();
    }

    private static string ModelListError(Exception ex, bool local) => ex switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
            "The provider refused access. Check your key or sign in again, then retry.",
        InvalidDataException => "No compatible catalog was found. Check the endpoint and protocol, or enter a model ID.",
        _ when local => "Couldn’t reach the local model server. Start it and try again. For a different port, choose Custom endpoint.",
        _ => "Couldn’t load the catalog. Check the endpoint and your connection, then retry or enter a model ID."
    };
}
