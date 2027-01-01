using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Messaging;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task PlatformsAsync(AgentHost host, PlatformCommand command, Func<bool> current, CancellationToken token)
    {
        bool direct = command.Name != null;
        while (current())
        {
            var snapshot = await Task.Run(() => host.Platforms.Read(token), token);
            if (!current()) return;
            PlatformStatus? selected = null;
            bool pause = false;
            if (direct)
            {
                selected = snapshot.Platforms.FirstOrDefault(row => row.Name == command.Name);
                pause = command.Pause == true;
                if (!snapshot.Running || selected == null || !(pause ? selected.CanPause : selected.CanResume))
                    throw new InvalidOperationException(pause
                        ? "Only a platform waiting to reconnect can be paused. Check /platforms."
                        : "Only a paused retry can be resumed. Check /platforms.");
            }
            else
            {
                var sheet = new Sheet("Messaging platforms", null, 640, 560);
                sheet.Form.Children.Add(Ui.Columns(Ui.Label(host.Profile.Name, "section"),
                    Ui.Label(snapshot.Running ? "HOST RUNNING" : "LOCAL STATUS", snapshot.Running ? "signal" : "muted"), "*,Auto"));
                if (!snapshot.Running)
                    sheet.Form.Children.Add(Ui.Label(snapshot.Platforms.Count == 0 ? snapshot.Summary :
                        "No running messaging host detected. These platforms are configured on this device.", "muted"));
                foreach (var row in snapshot.Platforms)
                {
                    var title = Ui.Label(row.Name);
                    var state = Ui.Label(row.State, row.CanPause || row.CanResume ? "signal" : "muted");
                    var item = new StackPanel { Spacing = 5 };
                    item.Children.Add(Ui.Columns(title, state, "120,*"));
                    if (row.CanPause && row.Attempts > 0)
                        item.Children.Add(Ui.Label(Ui.Quantity(row.Attempts, "failed attempt"), "muted"));
                    if (row.State == "failed")
                        item.Children.Add(Ui.Label("Check the configuration and restart messaging.", "muted"));
                    if (snapshot.Running && (row.CanPause || row.CanResume))
                    {
                        var button = Ui.Button(row.CanPause ? "Pause retries" : "Resume retries", (_, _) =>
                        {
                            selected = row;
                            pause = row.CanPause;
                            sheet.Close();
                        }, "outline");
                        button.VerticalAlignment = VerticalAlignment.Center;
                        AutomationProperties.SetName(button, (row.CanPause ? "Pause " : "Resume ") + row.Name + " retries");
                        sheet.Form.Children.Add(Ui.Columns(item, button, "*,Auto"));
                    }
                    else sheet.Form.Children.Add(item);
                }
                sheet.Form.Children.Add(new Separator());
                sheet.Form.Children.Add(Ui.Label("Pause affects the next retry on this host. Existing connections and deliveries can continue.", "muted"));
                bool refresh = false;
                sheet.Actions.Children.Insert(0, Ui.Button("Refresh", (_, _) => { refresh = true; sheet.Close(); }, "outline"));
                await sheet.OpenAsync(this, sheet.Cancel, token);
                if (refresh) continue;
                if (selected == null || !current()) return;
            }

            var confirm = new Sheet(pause ? "Pause reconnects?" : "Resume reconnects?",
                pause ? "Pause retries" : "Resume retries", 540, 335);
            confirm.Form.Children.Add(Ui.Label(host.Profile.Name + "   ·   " + selected.Name, "section"));
            confirm.Form.Children.Add(Ui.Label(selected.Description));
            confirm.Form.Children.Add(Ui.Label(pause
                ? "No new reconnect attempt will start for this platform until resumed or the host restarts. Already admitted work can finish."
                : "This platform can contact its service again and resume automatic replies. Provider charges may apply.", "muted"));
            if (await confirm.OpenAsync(this, confirm.Cancel, token) && current())
            {
                await Task.Run(() => host.Platforms.Apply(selected, pause, token), token);
                if (current())
                    _current.ShowNotice(selected.Name + (pause ? " retries paused." : " retries resumed."));
            }
            if (direct) return;
        }
    }
}
