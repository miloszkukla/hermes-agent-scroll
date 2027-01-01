using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task<StagedModel?> ChooseStagedModelAsync(Sheet owner, AgentHost host, CancellationToken token)
    {
        var copies = await host.ListStagedModelsAsync(token);
        var catalog = await Task.Run(() => LocalModelCatalog.Read(), token);
        if (!owner.IsVisible || host != _host || _closing || _gateway != null || token.IsCancellationRequested)
            return null;

        var sheet = new Sheet("Model library", null, 770, 680);
        var installed = new StackPanel { Spacing = 18 };
        var suggestions = new StackPanel { Spacing = 18 };
        var saved = new Button { Content = "Profile copies", Classes = { "outline" } };
        var compare = new Button { Content = "Model catalog", Classes = { "outline" } };
        var search = Ui.Input("", "Filter by model name");
        var entries = new List<(Control Row, string Name, bool Catalog)>();
        var missing = Ui.Label("No matching models.", "muted");
        StagedModel? selected = null;
        sheet.Form.Children.Add(Ui.Row(saved, compare));
        sheet.Form.Children.Add(search);
        sheet.Form.Children.Add(installed);
        sheet.Form.Children.Add(suggestions);
        sheet.Form.Children.Add(missing);
        installed.Children.Add(Ui.Label(host.Profile.Name + "  ·  " + Ui.Quantity(copies.Count, "local copy", "local copies"), "section"));
        installed.Children.Add(Ui.Label(copies.Count == 0
            ? "Choose an existing GGUF in the previous window and use Copy to profile. You can also inspect and launch an external file in place."
            : "Select a file to return to inspection. Each launch requires a separate review of the model and executable.", "muted"));
        foreach (var item in copies)
        {
            var labels = new StackPanel { Spacing = 5 };
            labels.Children.Add(Ui.Label(item.Model, "section"));
            labels.Children.Add(Ui.Label($"{Size(item.FileBytes)}  ·  Modified {item.LastWriteTimeUtc.LocalDateTime:g}"));
            labels.Children.Add(Ui.Label(Path.GetFileName(item.ModelPath), "muted"));
            var use = Ui.Button("Use file", (_, _) => { selected = item; sheet.Close(true); }, "outline");
            use.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(use, "Use file for " + item.Model);
            var row = Ui.Columns(labels, use, "*,Auto");
            installed.Children.Add(row);
            entries.Add((row, item.Model, false));
        }

        ShowCatalog(suggestions, catalog, entries);
        saved.Click += (_, _) => Show(false);
        compare.Click += (_, _) => Show(true);
        search.TextChanged += (_, _) => Filter();
        Show(copies.Count == 0);
        if (!await sheet.OpenAsync(owner, search, token)) return null;
        return selected;

        void Show(bool catalogView)
        {
            installed.IsVisible = !catalogView;
            suggestions.IsVisible = catalogView;
            saved.Classes.Set("selected", !catalogView);
            compare.Classes.Set("selected", catalogView);
            Filter();
        }

        void Filter()
        {
            var query = search.Text?.Trim() ?? "";
            bool found = false;
            foreach (var item in entries)
            {
                item.Row.IsVisible = item.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (item.Catalog == suggestions.IsVisible && item.Row.IsVisible) found = true;
            }
            missing.IsVisible = !found && (suggestions.IsVisible || copies.Count > 0);
        }
    }

    private static void ShowCatalog(StackPanel panel, LocalCatalogReport catalog,
        List<(Control Row, string Name, bool Catalog)> entries)
    {
        var machine = catalog.Hardware;
        var header = new StackPanel { Spacing = 7 };
        header.Children.Add(Ui.Label($"CPU text models  ·  {Size(machine.AvailableBytes)} available  ·  {Size(machine.BudgetBytes)} budget", "section"));
        header.Children.Add(Ui.Label(catalog.RecommendedId == null
            ? "No automatic recommendation for this memory and CPU estimate."
            : "Estimated match  ·  " + catalog.Models.First(item => item.Recommended).DisplayName, "signal"));
        header.Children.Add(Ui.Label("Bundled catalog estimates use one text sequence. Actual memory and speed can vary. Choose a trusted standalone GGUF in the previous window to inspect it. This list does not download files.", "muted"));
        panel.Children.Add(header);
        foreach (var item in catalog.Models.OrderByDescending(row => row.Recommended).ThenBy(row => row.ModelBytes))
        {
            var row = new StackPanel { Spacing = 5 };
            string caption = !item.Standalone ? "Split files unsupported" : item.State switch
            {
                LocalFitState.LikelyFits => "Likely to fit",
                LocalFitState.TooLarge => "Over budget",
                LocalFitState.UnsupportedContext => "Unsupported context",
                _ => "Fit unknown"
            };
            row.Children.Add(Ui.Columns(Ui.Label(item.DisplayName, "section"),
                Ui.Label(caption, item.State == LocalFitState.LikelyFits ? "signal" : "muted"), "*,Auto"));
            string detail = $"{item.Quant}  ·  {Size(item.ModelBytes)} of weights";
            if (item.Context is { } context)
                detail += $"  ·  {Size(item.RequiredBytes)} RAM at {context:N0} tokens";
            row.Children.Add(Ui.Label(detail));
            row.Children.Add(Ui.Label(item.Detail, "muted"));
            row.Children.Add(Ui.Label(item.Repository + "  /  " + (item.Standalone ? item.FileName : Ui.Quantity(item.FileCount, "file")), "muted"));
            panel.Children.Add(row);
            entries.Add((row, $"{item.Id} {item.DisplayName} {item.Quant} {item.Repository}", true));
        }
    }
}
