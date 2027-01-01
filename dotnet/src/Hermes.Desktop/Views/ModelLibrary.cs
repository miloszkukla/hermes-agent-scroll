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
        Task? operation = null;
        var installed = new StackPanel { Spacing = 18 };
        var suggestions = new StackPanel { Spacing = 18 };
        var saved = new Button { Content = "Profile copies", Classes = { "outline" } };
        var compare = new Button { Content = "Model catalog", Classes = { "outline" } };
        var search = Ui.Input("", "Filter by model name");
        var entries = new List<(Control Row, string Name, bool Catalog)>();
        var missing = Ui.Label("No matching models.", "muted");
        StagedModel? selected = null;
        var online = Ui.Button("Hugging Face…", (_, _) => Browse(null), "outline");
        ToolTip.SetTip(online, "Search online or inspect a public repository after review");
        sheet.Form.Children.Add(Ui.Row(saved, compare, online));
        sheet.Form.Children.Add(search);
        sheet.Form.Children.Add(installed);
        sheet.Form.Children.Add(suggestions);
        sheet.Form.Children.Add(missing);
        void ListCopies(bool downloaded)
        {
            installed.Children.Clear();
            entries.RemoveAll(entry => !entry.Catalog);
            installed.Children.Add(Ui.Label(host.Profile.Name + "  ·  " + Ui.Quantity(copies.Count, "local copy", "local copies"), "section"));
            if (downloaded) installed.Children.Add(Ui.Label("Saved to this profile. No model was started.", "signal"));
            installed.Children.Add(Ui.Label(copies.Count == 0
                ? "Use Copy to profile for a single GGUF or Assemble parts for a split model in the previous window."
                : "Verify a copy to check its SHA-256. Use file returns to inspection. Each launch requires a separate review.", "muted"));
            foreach (var item in copies) AddCopy(item);
        }

        void AddCopy(StagedModel item)
        {
            var labels = new StackPanel { Spacing = 5 };
            labels.Children.Add(Ui.Label(item.Model, "section"));
            labels.Children.Add(Ui.Label($"{Size(item.FileBytes)}  ·  Modified {item.LastWriteTimeUtc.LocalDateTime:g}"));
            var use = Ui.Button("Use file", (_, _) =>
            {
                if (operation is { IsCompleted: false }) return;
                selected = item;
                sheet.Close(true);
            }, "outline");
            use.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(use, "Use file for " + item.Model);
            var verify = Ui.Button("Verify copy", async (_, _) =>
            {
                if (operation is { IsCompleted: false } || !sheet.IsVisible || host != _host || _closing || _gateway != null) return;
                operation = VerifyProfileCopyAsync(sheet, host, item, lifetime.Token);
                try { await operation; }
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

        ListCopies(false);
        ShowCatalog(suggestions, catalog, entries, Browse);
        saved.Click += (_, _) => Show(false);
        compare.Click += (_, _) => Show(true);
        search.TextChanged += (_, _) => Filter();
        Show(copies.Count == 0);
        try { return await sheet.OpenAsync(owner, search, token) ? selected : null; }
        finally
        {
            await lifetime.CancelAsync();
            if (operation != null)
            {
                try { await operation; }
                catch (Exception) when (!sheet.IsVisible) { /* The owning action handles its own errors. */ }
            }
        }

        bool Current() => owner.IsVisible && sheet.IsVisible && host == _host && !_closing && !_checkingClose &&
            _gateway == null && !lifetime.IsCancellationRequested;

        async void Browse(string? repository)
        {
            if (operation is { IsCompleted: false } || !Current()) return;
            if (!CanManageProfile(_current, host) || _current.Submitting)
            {
                sheet.Fail(new InvalidOperationException("Use an idle private chat on this device to browse public models."));
                return;
            }
            sheet.Error.IsVisible = false;
            operation = BrowseAsync(repository);
            try { await operation; }
            catch (Exception)
            {
                if (Current()) sheet.Fail(new InvalidOperationException("Reopen Model library to check this profile’s copies."));
            }
        }

        async Task BrowseAsync(string? repository)
        {
            if (!await BrowseModelHubAsync(sheet, host, repository, Current, lifetime.Token) || !Current()) return;
            copies = await host.ListStagedModelsAsync(lifetime.Token);
            if (!Current()) return;
            ListCopies(true);
            search.Text = "";
            Show(false);
            saved.Focus();
            saved.BringIntoView();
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
        List<(Control Row, string Name, bool Catalog)> entries, Action<string?> browse)
    {
        var machine = catalog.Hardware;
        var header = new StackPanel { Spacing = 7 };
        header.Children.Add(Ui.Label($"Offline catalog  ·  CPU text models  ·  {Size(machine.AvailableBytes)} available  ·  {Size(machine.BudgetBytes)} budget", "section"));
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
            var repository = Ui.Label(item.Standalone ? item.Repository + "  /  " + item.FileName : item.Repository, "muted");
            var lookup = Ui.Button("Find online…", (_, _) => browse(item.Repository), "flat");
            AutomationProperties.SetName(lookup, "Find " + item.Repository + " on Hugging Face");
            row.Children.Add(Ui.Columns(repository, lookup, "*,Auto"));
            panel.Children.Add(row);
            entries.Add((row, $"{item.Id} {item.DisplayName} {item.Quant} {item.Repository}", true));
        }
    }
}
