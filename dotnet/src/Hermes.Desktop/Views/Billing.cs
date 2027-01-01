using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Hermes.Application;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task BillingAsync(AgentHost host, bool plan, Func<bool> current, CancellationToken token)
    {
        if (!host.Portal.IsSignedIn)
            throw new InvalidOperationException("Sign in to Nous Portal in Settings → Model before checking billing.");

        var sheet = new Sheet(plan ? "Nous plan" : "Nous billing", null, 570, 535);
        var status = Ui.Label("Contacting Nous Portal…", "muted");
        sheet.Form.Children.Add(Ui.Columns(Ui.Label(host.Profile.Name, "section"), Ui.Label("READ ONLY", "muted"), "*,Auto"));
        sheet.Form.Children.Add(status);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        sheet.Closed += (_, _) => request.Cancel();
        var watching = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        var close = sheet.OpenAsync(this, sheet.Cancel, token);
        try
        {
            Func<bool> valid;
            IReadOnlyList<(string Label, string Value)> rows;
            if (plan)
            {
                var response = await host.Portal.GetBillingPlanAsync(request.Token);
                valid = () => response.IsCurrent;
                rows = response.Rows;
            }
            else
            {
                var response = await host.Portal.GetBillingOverviewAsync(request.Token);
                valid = () => response.IsCurrent;
                rows = response.Rows;
            }
            if (!sheet.IsVisible || !current() || !valid()) return;
            watching.Tick += (_, _) =>
            {
                if (sheet.IsVisible && (!current() || !valid())) sheet.Close();
            };
            watching.Start();
            status.Text = "Signed-in account   ·   Nous Portal";
            int index = 0;
            foreach (var (label, value) in rows)
            {
                var figure = Ui.Label(value, index++ == 0 ? "display" : null);
                figure.HorizontalAlignment = HorizontalAlignment.Right;
                var key = Ui.Label(label, "muted");
                key.VerticalAlignment = VerticalAlignment.Center;
                sheet.Form.Children.Add(Ui.Columns(key, figure, "*,1.2*"));
            }
            sheet.Form.Children.Add(new Separator());
            sheet.Form.Children.Add(Ui.Label(plan
                ? "This view cannot change your subscription. Use /billing to check the credit balance separately."
                : "This is separate from local token estimates. Use /billing plan to check the subscription.", "muted"));
            await close;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (sheet.IsVisible && current())
            {
                status.Text = "No billing details were shown. Check your Nous Portal sign-in and try again.";
                await close;
            }
        }
        finally
        {
            watching.Stop();
            if (sheet.IsVisible) sheet.Close();
            await close;
            sheet.Form.Children.Clear();
        }
    }
}
