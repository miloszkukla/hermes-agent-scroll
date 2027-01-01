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
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? verification = null;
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
            ? "Use Copy to profile for a single GGUF or Assemble parts for a split model in the previous window."
            : "Verify a copy to check its SHA-256. Use file returns to inspection. Each launch requires a separate review.", "muted"));
        foreach (var item in copies)
        {
            var labels = new StackPanel { Spacing = 5 };
            labels.Children.Add(Ui.Label(item.Model, "section"));
            labels.Children.Add(Ui.Label($"{Size(item.FileBytes)}  ·  Modified {item.LastWriteTimeUtc.LocalDateTime:g}"));
            var use = Ui.Button("Use file", (_, _) =>
            {
                if (verification is { IsCompleted: false }) return;
                selected = item;
                sheet.Close(true);
            }, "outline");
            use.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(use, "Use file for " + item.Model);
            var verify = Ui.Button("Verify copy", async (_, _) =>
            {
                if (verification is { IsCompleted: false } || !sheet.IsVisible || host != _host || _closing || _gateway != null) return;
                verification = VerifyProfileCopyAsync(sheet, host, item, lifetime.Token);
                try { await verification; }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex) { if (sheet.IsVisible) sheet.Fail(ex); }
            }, "flat");
            AutomationProperties.SetName(verify, "Verify copy of " + item.Model);
            var buttons = Ui.Row(use, verify);
            buttons.VerticalAlignment = VerticalAlignment.Center;
            var name = Ui.Label(Path.GetFileName(item.ModelPath), "muted");
            name.FontFamily = Ui.Font("MonoFont");
            name.FontSize = 12;
            var row = new StackPanel { Spacing = 6, Children = { Ui.Columns(labels, buttons, "*,Auto"), name } };
            installed.Children.Add(row);
            entries.Add((row, item.Model, false));
        }

        ShowCatalog(suggestions, catalog, entries);
        saved.Click += (_, _) => Show(false);
        compare.Click += (_, _) => Show(true);
        search.TextChanged += (_, _) => Filter();
        Show(copies.Count == 0);
        try { return await sheet.OpenAsync(owner, search, token) ? selected : null; }
        finally
        {
            await lifetime.CancelAsync();
            if (verification != null)
            {
                try { await verification; }
                catch (Exception) when (!sheet.IsVisible) { /* Already handled by the verification action. */ }
            }
        }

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
        var match = catalog.Models.FirstOrDefault(item => item.Recommended);
        header.Children.Add(Ui.Label(match == null
            ? "No automatic recommendation for this memory and CPU estimate."
            : "Estimated match  ·  " + match.DisplayName + (match.RequiresAssembly ? "  ·  Assemble first" : ""), "signal"));
        header.Children.Add(Ui.Label("Estimates assume one text sequence and a single assembled GGUF. Actual memory and speed can vary. Use Assemble parts in the previous window for split models. This list does not download files.", "muted"));
        panel.Children.Add(header);
        foreach (var item in catalog.Models.OrderByDescending(row => row.Recommended).ThenBy(row => row.ModelBytes))
        {
            var row = new StackPanel { Spacing = 5 };
            string caption = item.State switch
            {
                LocalFitState.LikelyFits => "Likely to fit",
                LocalFitState.TooLarge => "Over budget",
                LocalFitState.UnsupportedContext => "Unsupported context",
                _ => "Fit unknown"
            };
            row.Children.Add(Ui.Columns(Ui.Label(item.DisplayName, "section"),
                Ui.Label(caption, item.State == LocalFitState.LikelyFits ? "signal" : "muted"), "*,Auto"));
            string detail = $"{item.Quant}  ·  {Size(item.ModelBytes)} of weights";
            if (item.RequiresAssembly) detail = "Assemble first  ·  " + detail;
            if (item.Context is { } context)
                detail += $"  ·  {Size(item.RequiredBytes)} RAM at {context:N0} tokens";
            row.Children.Add(Ui.Label(detail));
            row.Children.Add(Ui.Label(item.Detail, "muted"));
            row.Children.Add(Ui.Label(item.Standalone ? item.Repository + "  /  " + item.FileName : item.Repository, "muted"));
            panel.Children.Add(row);
            entries.Add((row, $"{item.Id} {item.DisplayName} {item.Quant} {item.Repository}", true));
        }
    }
}
