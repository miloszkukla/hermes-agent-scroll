using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.Server;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static async Task EditWebhookAsync(Window owner, DesktopApi api, WebhookRoute? route, CancellationToken token)
    {
        var sheet = new Sheet(route == null ? "Add webhook" : "Edit webhook", "Save route", 700, 790);
        var name = Ui.Input(route?.Name, "Route name");
        name.IsReadOnly = route != null;
        var signature = new ComboBox
        {
            ItemsSource = new[] { "generic", "github", "gitlab", "linear", "standard", "svix" },
            SelectedItem = route?.Signature ?? "generic"
        };
        var secret = Ui.Input(route?.SecretEnv, "Signing variable name");
        var events = Ui.Input(string.Join(", ", route?.Events ?? []), "Event names");
        var prompt = Ui.Input(route?.Prompt, "Prompt template", 4);
        prompt.MaxLength = 4096;
        var rate = ApiNumber(1, 300, route?.RateLimit ?? 30);
        var bytes = ApiNumber(1, 1048576, route?.MaxBodyBytes ?? 1048576);
        var timeout = ApiNumber(1, 300, route?.TimeoutSeconds ?? 60);
        var enabled = new CheckBox { Content = "Enable when the API starts", IsChecked = route?.Enabled ?? false };
        WebhookRoute Read()
        {
            var names = (events.Text ?? "").Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new(name.Text?.Trim() ?? "", signature.SelectedItem as string ?? "",
                secret.Text?.Trim() ?? "", prompt.Text ?? "", names, ApiValue(rate), ApiValue(bytes),
                ApiValue(timeout), enabled.IsChecked == true);
        }
        var body = sheet.Form.Children;
        body.Add(Ui.Columns(Ui.Field("Route name", name), Ui.Field("Signature", signature)));
        body.Add(Ui.Field("Signing secret variable", secret,
            "Enter a dedicated environment variable name. Never paste the secret. The URL will be /webhooks/ followed by this route’s name."));
        body.Add(Ui.Field("Accepted events", events, "Separate event names with commas. Leave empty to accept all events."));
        body.Add(Ui.Field("Model prompt", prompt,
            "Use fields such as {event_type} or {build.id}. An empty prompt includes the whole event. Payloads can contain private information."));
        var fields = new Grid { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 10 };
        var limits = new[] { Ui.Field("Requests per minute", rate), Ui.Field("Max body bytes", bytes), Ui.Field("Timeout in seconds", timeout) };
        for (int i = 0; i < limits.Length; i++)
        {
            Grid.SetColumn(limits[i], i);
            fields.Children.Add(limits[i]);
        }
        body.Add(fields);
        body.Add(enabled);
        body.Add(Ui.Button("Preview sample", async (_, _) =>
        {
            try
            {
                sheet.Error.IsVisible = false;
                await WebhookExampleAsync(sheet, Read(), token);
            }
            catch (Exception ex) { if (sheet.IsVisible) sheet.Fail(ex); }
        }, "outline"));
        body.Add(Ui.Label("Preview renders sample JSON on this device. Saving a route does not start the API.", "muted"));
        sheet.Save = () =>
        {
            var next = Read();
            if (route == null) api.Create(next);
            else api.Update(next);
            return Task.CompletedTask;
        };
        await sheet.OpenAsync(owner, route == null ? name : secret, token);
    }

    private static async Task WebhookExampleAsync(Window owner, WebhookRoute route, CancellationToken token)
    {
        const string example = """
            {
              "type": "build.finished",
              "repository": { "name": "demo" },
              "build": { "id": 17, "status": "passed" }
            }
            """;
        var sheet = new Sheet("Webhook preview", null, 640, 660);
        var sample = Ui.Input(example, "Sample JSON", 6);
        sample.MaxLength = 65000;
        sample.FontFamily = Ui.Font("MonoFont");
        var header = Ui.Input(null, "Optional event header");
        var output = new StackPanel { Spacing = 10 };
        void Preview()
        {
            output.Children.Clear();
            sheet.Error.IsVisible = false;
            try
            {
                var response = DesktopApi.Preview(route, sample.Text ?? "",
                    string.IsNullOrWhiteSpace(header.Text) ? null : header.Text.Trim());
                string message = response.Accepted ? "MATCHED" : "FILTERED";
                output.Children.Add(Ui.Label(message + "    //    " + response.EventType, "signal"));
                output.Children.Add(new SelectableTextBlock
                {
                    Text = response.Accepted ? response.Prompt : "This event would be ignored.",
                    TextWrapping = TextWrapping.Wrap, LineHeight = 22
                });
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }
        sheet.Form.Children.Add(Ui.Label("This checks the event filter and prompt only. No request is sent, signed or saved.", "muted"));
        if (route.Signature is "github" or "gitlab") sheet.Form.Children.Add(Ui.Field("Event header", header));
        sheet.Form.Children.Add(Ui.Field("Sample JSON", sample));
        sheet.Form.Children.Add(Ui.Button("Render preview", (_, _) => Preview(), "outline"));
        sheet.Form.Children.Add(output);
        sample.TextChanging += (_, _) => output.Children.Clear();
        header.TextChanging += (_, _) => output.Children.Clear();
        Preview();
        await sheet.OpenAsync(owner, token: token);
    }
}
