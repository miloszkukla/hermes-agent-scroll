using Avalonia.Controls;
using Hermes.Images;

namespace Hermes.Desktop.Views;

internal sealed class ImageSettings
{
    internal StackPanel Form { get; } = new() { Spacing = 16, Margin = new(0, 10, 0, 0) };
    private readonly CheckBox _enabled = new() { Content = "Offer image generation to the agent" };
    private readonly TextBox _address = Ui.Input(null, "Image API base URL");
    private readonly TextBox _model = Ui.Input(null, "Image model ID");
    private readonly TextBox _key = Ui.Input(null, "Image key variable");
    private readonly ComboBox _quality = new() { ItemsSource = new[] { "Provider default", "auto", "low", "medium", "high", "xhigh", "max" } };
    private readonly NumericUpDown _timeout = new() { Minimum = 1, Maximum = 600, Increment = 15 };
    private readonly CheckBox _base64 = new() { Content = "Request b64_json explicitly" };

    internal ImageSettings(ImageOptions? original)
    {
        _enabled.IsChecked = original != null;
        _address.Text = original?.BaseUrl ?? "https://api.openai.com/v1";
        _model.Text = original?.Model;
        _key.Text = original?.KeyVariable;
        _quality.SelectedItem = original?.Quality ?? "Provider default";
        _timeout.Value = original?.TimeoutSeconds ?? 120;
        _base64.IsChecked = original?.RequestBase64 ?? false;
        _address.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) _key.Text = ""; };

        Form.Children.Add(_enabled);
        Form.Children.Add(Ui.Label("Use an OpenAI-compatible image endpoint. Review each prompt before it leaves this device. Image requests can incur separate charges.", "muted"));
        var fields = new StackPanel { Spacing = 14, IsVisible = _enabled.IsChecked == true };
        fields.Children.Add(Ui.Field("Endpoint", _address, "Use HTTPS or a local server. Changing the endpoint clears the key variable."));
        fields.Children.Add(Ui.Columns(Ui.Field("Model", _model), Ui.Field("Key variable", _key)));
        fields.Children.Add(Ui.Label("Enter the name of the environment variable holding the API key. Image requests never reuse the chat key automatically.", "muted"));
        fields.Children.Add(Ui.Columns(Ui.Field("Quality", _quality), Ui.Field("Timeout in seconds", _timeout)));
        fields.Children.Add(_base64);
        fields.Children.Add(Ui.Label("Use this for servers that require a response_format parameter. The agent accepts only image bytes returned directly by the provider.", "muted"));
        _enabled.IsCheckedChanged += (_, _) => fields.IsVisible = _enabled.IsChecked == true;
        Form.Children.Add(fields);
        Form.Children.Add(Ui.Label("Choose Ask mode and enable Image generation under Tools. Browse saved results with /images or open Artifacts. Files stay in this profile until you delete them.", "muted"));
    }

    internal ImageOptions? Value => _enabled.IsChecked != true ? null : new ImageOptions(
        _address.Text?.Trim() ?? "", _model.Text?.Trim() ?? "",
        string.IsNullOrWhiteSpace(_key.Text) ? null : _key.Text.Trim(), _quality.SelectedIndex > 0 ? (string?)_quality.SelectedItem : null,
        _base64.IsChecked == true, (int)(_timeout.Value ?? 120));
}
