using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

internal sealed class SshGatewayEditor
{
    internal StackPanel Form { get; } = new() { Spacing = 14, IsVisible = false };
    internal TextBox Target { get; } = Ui.Input(null, "user@host or SSH alias");
    internal TextBox Profile { get; } = Ui.Input("", "Remote profile");
    internal TextBox Port { get; } = Ui.Input("", "From SSH config");
    internal TextBox Command { get; } = Ui.Input("hermes", "Hermes on remote host");
    internal CheckBox Start { get; } = new() { Content = "Start the remote gateway if needed" };

    internal SshGatewayEditor()
    {
        Form.Children.Add(Ui.Label(
            "Connect to an existing Hermes installation through OpenSSH. Use a host and SSH configuration you trust. " +
            "Key authentication and a verified host key must already work without a password prompt.", "muted"));
        Form.Children.Add(Ui.Columns(Ui.Field("SSH destination", Target), Ui.Field("Port", Port), "2*,*"));
        Form.Children.Add(Ui.Field("Hermes profile", Profile, "Leave blank for the remote default profile."));
        Form.Children.Add(Ui.Field("Remote executable", Command, "Enter the installed command or its path on the remote machine."));
        Form.Children.Add(Start);
        foreach (var field in new[] { Target, Profile, Port, Command })
            field.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Start.IsChecked = false; };
    }

    internal GatewayBookmark Read(string name)
    {
        string? profile = string.IsNullOrWhiteSpace(Profile.Text) ? null : Profile.Text.Trim();
        int? port = string.IsNullOrWhiteSpace(Port.Text) ? null :
            int.TryParse(Port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 65535
                ? value : throw new ArgumentException("Enter an SSH port between 1 and 65535 or leave the field blank.");
        return new(name, Target.Text?.Trim() ?? "", RemoteHermes: Command.Text?.Trim() ?? "", GatewayProfile: profile, Port: port);
    }

    internal void Fill(GatewayBookmark row)
    {
        Target.Text = row.Address;
        Profile.Text = row.GatewayProfile ?? "";
        Port.Text = row.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        Command.Text = row.RemoteHermes!;
        Start.IsChecked = false;
    }

    internal Task ConnectAsync(GatewayClient client, CancellationToken token)
    {
        var row = Read("SSH");
        return client.ConnectSshAsync(row.Address, row.GatewayProfile, row.Port, row.RemoteHermes!, Start.IsChecked == true, token);
    }
}

internal sealed class GatewayAddressPanel
{
    private readonly GatewayBookmarks _book;
    private readonly Sheet _owner;
    private readonly ComboBox _mode;
    private readonly RemoteConnectionEditor _remote;
    private readonly SshGatewayEditor _ssh;
    private readonly CancellationToken _token;
    private readonly ComboBox _saved = new() { PlaceholderText = "Choose a saved address" };
    private readonly Button _forget;
    internal Control Picker { get; }
    internal Button Save { get; }

    internal GatewayAddressPanel(Profile profile, Sheet owner, ComboBox mode, RemoteConnectionEditor remote,
        SshGatewayEditor ssh, CancellationToken token)
    {
        _book = new(profile);
        _owner = owner;
        _mode = mode;
        _remote = remote;
        _ssh = ssh;
        _token = token;
        _forget = Ui.Button("Forget", async (_, _) => await GuardAsync(ForgetAsync), "flat");
        _forget.VerticalAlignment = VerticalAlignment.Bottom;
        Picker = Ui.Columns(Ui.Field("Saved addresses", _saved), _forget, "*,Auto");
        bool applying = false;
        void ClearSelection()
        {
            if (!applying) _saved.SelectedIndex = -1;
        }
        _mode.SelectionChanged += (_, _) => ClearSelection();
        _remote.Authentication.SelectionChanged += (_, _) => ClearSelection();
        foreach (var field in new[] { _remote.Origin, _ssh.Target, _ssh.Port, _ssh.Profile, _ssh.Command })
            field.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ClearSelection(); };
        _saved.SelectionChanged += (_, _) =>
        {
            _forget.IsEnabled = _saved.SelectedItem is GatewayBookmark;
            if (_saved.SelectedItem is not GatewayBookmark row) return;
            applying = true;
            try
            {
                _remote.ClearCredentials();
                _mode.SelectedIndex = row.IsSsh ? 4 : 3;
                if (row.IsSsh) _ssh.Fill(row);
                else
                {
                    _remote.Origin.Text = row.Address;
                    _remote.Authentication.SelectedItem = row.Authentication == RemoteGatewayAuthentication.Bearer ?
                        "Bearer token" : "Session token";
                }
            }
            finally { applying = false; }
        };
        Save = Ui.Button("Save address", async (_, _) => await GuardAsync(SaveAsync), "outline");
        Save.IsVisible = false;
        try { Reload(); }
        catch (Exception ex) { Picker.IsVisible = false; owner.Fail(ex); }
    }

    private void Reload()
    {
        var rows = _book.List();
        _saved.ItemsSource = rows;
        _saved.SelectedIndex = -1;
        _forget.IsEnabled = false;
        Picker.IsVisible = rows.Count != 0;
    }

    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { if (!_token.IsCancellationRequested) _owner.Fail(ex); }
    }

    private async Task SaveAsync()
    {
        bool ssh = _mode.SelectedIndex == 4;
        var address = ssh ? _ssh.Read("") : new GatewayBookmark("", _remote.Origin.Text?.Trim() ?? "",
            (RemoteGatewayAuthentication)_remote.Authentication.SelectedIndex);
        var sheet = new Sheet("Save address", "Save", 500, 370);
        var name = Ui.Input("", "Connection name");
        sheet.Form.Children.Add(Ui.Label(address.Address, "section"));
        sheet.Form.Children.Add(Ui.Label(
            "Only the address and connection settings are saved for this profile. Credentials and permission to start a gateway stay out of the bookmark.", "muted"));
        sheet.Form.Children.Add(Ui.Field("Name", name));
        sheet.Save = () =>
        {
            _book.Add(address with { Name = name.Text?.Trim() ?? "" });
            return Task.CompletedTask;
        };
        if (await sheet.OpenAsync(_owner, name, _token)) Reload();
    }

    private async Task ForgetAsync()
    {
        if (_saved.SelectedItem is not GatewayBookmark row) return;
        var sheet = new Sheet("Forget address?", "Forget", 480, 300);
        sheet.Form.Children.Add(Ui.Label(row.Name, "section"));
        sheet.Form.Children.Add(Ui.Label($"Remove {row.Address} from this profile? Saved drafts and the remote service are unaffected.", "muted"));
        if (!await sheet.OpenAsync(_owner, sheet.Cancel, _token)) return;
        _book.Remove(row);
        Reload();
    }
}
