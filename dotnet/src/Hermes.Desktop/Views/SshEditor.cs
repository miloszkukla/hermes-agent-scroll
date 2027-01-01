using Avalonia.Controls;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

internal sealed class SshEditor
{
    private readonly CheckBox _enabled;
    private readonly TextBox _server;
    private readonly TextBox _user;
    private readonly NumericUpDown _port;
    private readonly TextBox _directory;
    private readonly TextBox _identity;
    private readonly TextBox _knownHosts;
    private readonly TextBox _client;

    public StackPanel Form { get; } = new() { Spacing = 8 };
    public SshTerminalOptions? Value => _enabled.IsChecked != true ? null : new(
        Text(_server) ?? "", Text(_user) ?? "", Text(_directory) ?? "~", (int)(_port.Value ?? 22),
        Text(_identity), Text(_knownHosts), Text(_client));

    private static string? Text(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();

    public SshEditor(SshTerminalOptions? ssh, CheckBox docker)
    {
        _enabled = new CheckBox { Content = "Run terminal commands over SSH", IsChecked = ssh != null };
        _server = Ui.Input(ssh?.Host, "SSH host");
        _user = Ui.Input(ssh?.User, "Login name");
        _port = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = ssh?.Port ?? 22 };
        _directory = Ui.Input(ssh?.RemoteDirectory, "~");
        _identity = Ui.Input(ssh?.IdentityFile, "Optional local identity file path");
        _knownHosts = Ui.Input(ssh?.KnownHostsFile, "Optional local known_hosts file path");
        _client = Ui.Input(ssh?.Executable, "Optional absolute OpenSSH path");
        var fields = new StackPanel { IsVisible = ssh != null, Spacing = 10 };
        fields.Children.Add(Ui.Label("Commands and Git checks use this remote account after approval. Project files stay local. Stopping SSH may leave a remote command running.", "muted"));
        fields.Children.Add(Ui.Columns(Ui.Field("Host", _server), Ui.Field("Port", _port), "*,145"));
        fields.Children.Add(Ui.Columns(Ui.Field("User", _user), Ui.Field("Remote working directory", _directory)));
        fields.Children.Add(Ui.Field("Identity file", _identity, "Use a local path or an SSH agent. Never paste a private key."));
        fields.Children.Add(Ui.Field("Known hosts", _knownHosts, "The host must already be trusted. Interactive prompts are disabled."));
        fields.Children.Add(Ui.Field("SSH client", _client));
        _enabled.IsCheckedChanged += (_, _) =>
        {
            fields.IsVisible = _enabled.IsChecked == true;
            if (fields.IsVisible) docker.IsChecked = false;
        };
        docker.IsCheckedChanged += (_, _) => { if (docker.IsChecked == true) _enabled.IsChecked = false; };
        Form.Children.Add(_enabled);
        Form.Children.Add(fields);
    }
}
