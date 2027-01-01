using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.Desktop.Views;

internal sealed class FallbackEditor
{
    private readonly List<RouteEditor> _routes = [];
    private readonly StackPanel _fields = new() { Spacing = 22 };
    private readonly Button _add;
    private readonly Sheet _sheet = new("Fallback models", "Apply", 690, 790);

    internal FallbackEditor(FallbackPlan? plan)
    {
        _sheet.Form.Children.Add(Ui.Label(
            "If a provider is unavailable before it starts a response, Hermes can offer another model. " +
            "You approve the destination before it receives the active conversation.", "muted"));
        _sheet.Form.Children.Add(_fields);
        _add = Ui.Button("Add fallback", (_, _) =>
        {
            var next = new RouteEditor(null);
            _routes.Add(next);
            Refresh();
            next.Model.Focus();
        }, "outline");
        _sheet.Form.Children.Add(_add);
        _sheet.Form.Children.Add(Ui.Label(
            "Up to three providers, in order. Only interactive chats can switch. Use separate key variables for different endpoints. " +
            "Remove all routes to turn this off.", "muted"));
        if (plan != null)
            foreach (var route in plan.Routes()) _routes.Add(new(route));
        Refresh();
    }

    private void Refresh()
    {
        _fields.Children.Clear();
        _add.IsEnabled = _routes.Count < FallbackChatProvider.MaximumFallbacks;
        if (_routes.Count == 0) _fields.Children.Add(Ui.Label("No fallback models", "section"));
        foreach (var route in _routes)
        {
            var position = _routes.IndexOf(route);
            var actions = Ui.Row();
            if (position != 0)
                actions.Children.Add(Ui.Button("Move up", (_, _) =>
                {
                    _routes.Remove(route);
                    _routes.Insert(position - 1, route);
                    Refresh();
                }, "flat"));
            actions.Children.Add(Ui.Button("Remove", (_, _) => { _routes.Remove(route); Refresh(); }, "flat"));
            var label = Ui.Label($"ROUTE  //  {position + 1:D2}", "signal");
            label.VerticalAlignment = VerticalAlignment.Center;
            route.Header.Child = Ui.Columns(label, actions, "*,Auto");
            _fields.Children.Add(route.Form);
        }
    }

    internal async Task ShowAsync(Sheet parent, Func<Preferences> current, Action<FallbackPlan?> apply, CancellationToken token)
    {
        _sheet.Save = () =>
        {
            var items = _routes.Select(route => route.Read()).ToList();
            FallbackPlan? value = items.Count == 0 ? null : new(items[0], items.ElementAtOrDefault(1), items.ElementAtOrDefault(2));
            (current() with { Fallbacks = value }).Validate();
            apply(value);
            return Task.CompletedTask;
        };
        await _sheet.OpenAsync(parent, _sheet.Cancel, token);
    }

    internal sealed class RouteEditor
    {
        internal readonly Border Header = new();
        internal readonly StackPanel Form = new() { Spacing = 10 };
        internal readonly TextBox Model;
        private readonly TextBox _url;
        private readonly TextBox _key;
        private readonly ComboBox _protocol;

        internal RouteEditor(FallbackEndpoint? value, string role = "Fallback")
        {
            Model = Ui.Input(value?.Model, role + " model ID");
            _url = Ui.Input(value?.BaseUrl, role + " base URL");
            _key = Ui.Input(value?.KeyVariable, role + " key variable");
            _protocol = new() { ItemsSource = Enum.GetValues<ProviderKind>(), SelectedItem = value?.Protocol ?? ProviderKind.ChatCompletions };
            var presets = ProviderPreset.All;
            var preset = new ComboBox
            {
                ItemsSource = presets.Select(p => p.Name).Append("Custom endpoint").ToArray(),
                SelectedIndex = presets.ToList().FindIndex(p => p.BaseUrl == value?.BaseUrl)
            };
            if (preset.SelectedIndex == -1) preset.SelectedIndex = presets.Count;
            _url.PropertyChanged += (_, e) =>
            {
                if (e.Property != TextBox.TextProperty) return;
                _key.Text = "";
                if (preset.SelectedIndex >= 0 && preset.SelectedIndex < presets.Count &&
                    presets[preset.SelectedIndex].BaseUrl != _url.Text) preset.SelectedIndex = presets.Count;
            };
            preset.SelectionChanged += (_, _) =>
            {
                if (preset.SelectedIndex < 0 || preset.SelectedIndex >= presets.Count) return;
                var entry = presets[preset.SelectedIndex];
                _url.Text = entry.BaseUrl;
                _key.Text = entry.KeyVariable;
                _protocol.SelectedItem = entry.Kind;
                Model.Text = "";
            };
            Form.Children.Add(Header);
            Form.Children.Add(Ui.Columns(Ui.Field("Provider", preset), Ui.Field("API protocol", _protocol)));
            Form.Children.Add(Ui.Field("Base URL", _url));
            Form.Children.Add(Ui.Columns(Ui.Field("Model", Model), Ui.Field("Key variable", _key)));
        }

        internal FallbackEndpoint Read() => new((ProviderKind)_protocol.SelectedItem!,
            _url.Text?.Trim().TrimEnd('/') ?? "", Model.Text?.Trim() ?? "", _key.Text?.Trim() ?? "");
    }
}
