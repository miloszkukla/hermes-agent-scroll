using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Routines;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task<string?> BlueprintAsync(AgentHost host, BlueprintCommand command, Func<bool> current,
        CancellationToken token)
    {
        if (command.Candidates.Count == 0)
            throw new ArgumentException("No matching template. Open /blueprint to browse all templates.");
        AutomationBlueprint? template = command.Candidates.Count == 1 ? command.Candidates[0] :
            await SelectBlueprintAsync(host, command, token);
        if (!current()) return null;
        if (template == null) return "";
        if (host.BlueprintBlocker(template.Key) is { } reason) throw new InvalidOperationException(reason);
        if (command.Values.Keys.Except(template.Slots.Select(s => s.Name)).Any())
            throw new ArgumentException("Available fields are " + string.Join(", ", template.Slots.Select(s => s.Name)) + ".");
        var sheet = new Sheet(template.Title, "Review schedule", 650, 645);
        sheet.Form.Children.Add(Ui.Label(template.Description, "muted"));
        var inputs = new Dictionary<string, Func<string>>(StringComparer.Ordinal);
        Control? first = null;
        foreach (var slot in template.Slots)
        {
            bool delivery = slot.Name == "deliver";
            string? value = command.Values.GetValueOrDefault(slot.Name) ?? (delivery ? "local" : slot.Default);
            string hint = delivery ? DeliveryHint(host) : slot.Help;
            Control editor;
            if (slot.Options.Count > 0 && slot.Strict && !delivery)
            {
                var choice = new ComboBox
                {
                    ItemsSource = slot.Options, SelectedItem = value, HorizontalAlignment = HorizontalAlignment.Stretch
                };
                if (value != null && !slot.Options.Contains(value))
                    throw new ArgumentException($"Choose one of {string.Join(", ", slot.Options)} for {slot.Name}.");
                inputs.Add(slot.Name, () => choice.SelectedItem as string ?? "");
                editor = choice;
            }
            else
            {
                var input = Ui.Input(value, slot.Label);
                input.MaxLength = BlueprintCatalog.MaxFieldLength;
                inputs.Add(slot.Name, () => input.Text?.Trim() ?? "");
                editor = input;
            }
            AutomationProperties.SetName(editor, slot.Label);
            first ??= editor;
            sheet.Form.Children.Add(Ui.Field(slot.Label, editor, hint.Length == 0 ? null : hint));
        }
        RoutinePreview? reviewed = null;
        sheet.Save = () =>
        {
            if (current()) reviewed = host.PreviewBlueprint(template.Key, inputs.ToDictionary(p => p.Key, p => p.Value()));
            return Task.CompletedTask;
        };
        if (!await sheet.OpenAsync(this, first, token) || !current() || reviewed == null) return null;
        return await ApproveRoutineAsync(host, reviewed, current, token);
    }

    private static string DeliveryHint(AgentHost host)
    {
        const string local = "Use local to save replies in the routine inbox.";
        try
        {
            var aliases = host.Reports.Destinations(host.Profile.Name).Select(route => route.Alias).ToArray();
            return aliases.Length == 0 ? local : local + " Available report aliases include " + string.Join(", ", aliases) + ".";
        }
        catch (InvalidOperationException) { return local + " Check the report configuration before choosing an alias."; }
    }

    private async Task<AutomationBlueprint?> SelectBlueprintAsync(AgentHost host, BlueprintCommand command,
        CancellationToken token)
    {
        var sheet = new Sheet("Routine templates", null, 780, 665);
        var entries = command.Candidates.Select(template => (Template: template, Reason: host.BlueprintBlocker(template.Key)))
            .OrderBy(item => item.Reason != null).ToArray();
        int ready = entries.Count(item => item.Reason == null);
        string title = command.Query.Length == 0 ? $"{ready} available   ·   {entries.Length} templates" :
            $"{entries.Length} matches   ·   {ready} available";
        var search = Ui.Input(null, "Find a template");
        sheet.Form.Children.Add(Ui.Label(title, "signal"));
        sheet.Form.Children.Add(search);
        var items = new StackPanel { Spacing = 16 };
        sheet.Form.Children.Add(items);
        AutomationBlueprint? selected = null;
        void Populate()
        {
            items.Children.Clear();
            var filter = search.Text?.Trim() ?? "";
            foreach (var (template, reason) in entries)
            {
                if (filter.Length > 0 && !(template.Key + " " + template.Title + " " + template.Description)
                    .Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                var text = new StackPanel { Spacing = 4 };
                text.Children.Add(Ui.Label(template.Title, "section"));
                text.Children.Add(Ui.Label(template.Description, "muted"));
                text.Children.Add(Ui.Label(reason ?? template.ScheduleHuman, reason == null ? "signal" : "muted"));
                var choose = Ui.Button(reason == null ? "Set up" : "Unavailable", (_, _) =>
                {
                    selected = template;
                    sheet.Close(true);
                }, "outline");
                choose.IsEnabled = reason == null;
                AutomationProperties.SetName(choose, "Set up " + template.Title);
                items.Children.Add(Ui.Columns(text, choose, "*,Auto"));
            }
            if (items.Children.Count == 0) items.Children.Add(Ui.Label("No matching template.", "muted"));
        }
        search.TextChanged += (_, _) => Populate();
        Populate();
        return await sheet.OpenAsync(this, search, token) ? selected : null;
    }
}
