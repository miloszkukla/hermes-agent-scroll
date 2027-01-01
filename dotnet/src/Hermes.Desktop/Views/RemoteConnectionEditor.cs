using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

internal sealed class RemoteConnectionEditor
{
    internal StackPanel Form { get; } = new() { Spacing = 14, IsVisible = false };
    internal TextBox Origin { get; } = Ui.Input(null, "https://gateway.example.com");
    internal ComboBox Authentication { get; } = new()
    {
        ItemsSource = new[] { "Session token", "Bearer token" }, SelectedIndex = 0
    };
    internal TextBox Credential { get; } = Secret("Remote gateway credential");
    internal TextBox AccessId { get; } = Secret("CF-Access-Client-Id");
    internal TextBox AccessSecret { get; } = Secret("CF-Access-Client-Secret");
    internal TextBox ApiKey { get; } = Secret("X-Api-Key");
    private readonly TextBlock _status = Ui.Label("", "muted");
    private int _revision;

    internal RemoteConnectionEditor(CancellationToken token)
    {
        var probe = Ui.Button("Check server", async (sender, _) =>
        {
            if (sender is not Button button) return;
            int request = ++_revision;
            try
            {
                button.IsEnabled = false;
                _status.Text = "Checking gateway…";
                var result = await GatewayClient.DiscoverRemoteAsync(Address(), Headers(), token);
                if (request != _revision || token.IsCancellationRequested) return;
                var kind = result.SuggestedAuthentication == RemoteGatewayAuthentication.SessionToken
                    ? "session token" : "bearer token";
                _status.Text = result.GatewayRunning ? $"Gateway available. Try a {kind}."
                    : "The server responded, but its gateway is offline.";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (request == _revision && !token.IsCancellationRequested) _status.Text = Ui.Error(ex);
            }
            finally { button.IsEnabled = true; }
        }, "outline");
        probe.VerticalAlignment = VerticalAlignment.Bottom;
        Form.Children.Add(Ui.Columns(Ui.Field("Gateway URL", Origin), probe, "*,Auto"));
        Form.Children.Add(Ui.Label("Check server sends only the optional proxy credentials. Connect sends your token to this server and requests a single-use ticket.", "muted"));
        Form.Children.Add(_status);
        Form.Children.Add(Ui.Field("Authentication", Authentication));
        Form.Children.Add(Ui.Field("Token", Credential, "Credentials stay in memory until you disconnect."));
        var fields = new StackPanel { Spacing = 10 };
        fields.Children.Add(Ui.Field("Cloudflare Access client ID", AccessId));
        fields.Children.Add(Ui.Field("Cloudflare Access client secret", AccessSecret));
        fields.Children.Add(Ui.Field("Proxy API key", ApiKey));
        Form.Children.Add(new Expander { Header = "Access proxy headers", Content = fields, HorizontalAlignment = HorizontalAlignment.Stretch });
        Origin.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ClearCredentials(); };
        Authentication.SelectionChanged += (_, _) => ClearCredentials();
        foreach (var field in new[] { AccessId, AccessSecret, ApiKey })
            field.PropertyChanged += (_, e) =>
            {
                if (e.Property != TextBox.TextProperty) return;
                ++_revision;
                _status.Text = "";
            };
    }

    private static TextBox Secret(string hint)
    {
        var box = Ui.Input(null, hint);
        box.PasswordChar = '●';
        return box;
    }

    private Uri Address() => Uri.TryCreate(Origin.Text?.Trim(), UriKind.Absolute, out var url)
        ? url : throw new ArgumentException("Enter the base URL of your Hermes gateway.");

    internal Dictionary<string, string> Headers()
    {
        var headers = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(AccessId.Text)) headers["CF-Access-Client-Id"] = AccessId.Text;
        if (!string.IsNullOrEmpty(AccessSecret.Text)) headers["CF-Access-Client-Secret"] = AccessSecret.Text;
        if (!string.IsNullOrEmpty(ApiKey.Text)) headers["X-Api-Key"] = ApiKey.Text;
        return headers;
    }

    internal void ClearCredentials()
    {
        ++_revision;
        Credential.Text = AccessId.Text = AccessSecret.Text = ApiKey.Text = "";
        _status.Text = "";
    }

    internal Task ConnectAsync(GatewayClient client, CancellationToken token) =>
        client.ConnectRemoteAsync(Address(), Credential.Text ?? "", (RemoteGatewayAuthentication)Authentication.SelectedIndex, Headers(), token);
}
