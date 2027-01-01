using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task UsageAsync()
    {
        var chat = _current;
        if (chat.IsGroup)
        {
            await ShowTextAsync("Group usage", "The gateway owns the member conversations. Check each participating agent for its recorded model usage.");
            return;
        }
        if (chat.Remote) { await GatewayCommandAsync("/status"); return; }
        var host = _host;
        var token = _lifetime.Token;
        var sheet = new Sheet("Token usage", null, 760, 760);
        var period = new ComboBox
        {
            ItemsSource = new[] { "Last 7 days", "Last 30 days", "All time" }, SelectedIndex = 2,
            HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 162
        };
        AutomationProperties.SetName(period, "Usage period");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var details = new StackPanel { Spacing = 16 };
        var id = chat.Id;
        var workspace = chat.Workspace;
        var budget = await Task.Run(() => id == null
            ? host.NewContextBreakdown(workspace, token, canUseDesktop: true)
            : host.ContextBreakdown(id, token, canUseDesktop: true), token);
        long context = budget.ContextUsed;
        if (chat != _current || host != _host) return;
        var current = Ui.Label("", "signal");
        sheet.Form.Children.Add(current);
        sheet.Form.Children.Add(Ui.Columns(Ui.Label(chat.Usage, "section"), Ui.Label($"Estimated context   {context:N0} / {host.Settings.ContextWindow:N0}", "muted"), "*,Auto"));
        sheet.Form.Children.Add(new ProgressBar { Height = 4, Maximum = host.Settings.ContextWindow, Value = Math.Min(context, host.Settings.ContextWindow) });
        sheet.Form.Children.Add(new Separator());
        var profile = Ui.Label(host.Profile.Name, "display");
        profile.FontSize = 23;
        sheet.Form.Children.Add(Ui.Columns(profile, period, "*,Auto"));
        sheet.Form.Children.Add(details);
        string? route = null;
        sheet.Actions.Children.Insert(0, Ui.Button("Activity insights", (_, _) => { route = "insights"; sheet.Close(); }, "outline"));
        sheet.Actions.Children.Insert(0, Ui.Button("Context", (_, _) => { route = "context"; sheet.Close(); }, "outline"));

        int request = 0;
        async Task Update()
        {
            int generation = ++request;
            int days = period.SelectedIndex switch { 0 => 7, 1 => 30, _ => 0 };
            var report = await Task.Run(() => days == 0 ? host.Store.Usage() : host.Store.Usage(today.AddDays(1 - days), today), token);
            UsageEstimate? estimate = null;
            string? priceError = null;
            try { estimate = await Task.Run(() => UsagePricing.Estimate(host.Profile, report), token); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                priceError = "Check your token prices in Settings. Usage totals are still available.";
            }
            MixtureLabels? labels;
            try { labels = await Task.Run(() => host.Mixtures.Labels(host.Mixtures.Read()), token); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { labels = null; }
            if (request != generation || host != _host) return;
            var names = new UsageLabels(labels == null ? null : labels.Visible);
            current.Text = "CURRENT CHAT  //  " + names.Title(chat.Title);
            details.Children.Clear();
            var counters = new Grid { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 14 };
            int index = 0;
            foreach (var (name, value) in new[] { ("INPUT", report.Totals.InputTokens), ("OUTPUT", report.Totals.OutputTokens), ("CACHED", report.Totals.CachedTokens) })
            {
                var number = Ui.Label($"{value:N0}");
                number.FontWeight = FontWeight.SemiBold;
                number.FontSize = 21;
                var cell = new StackPanel { Spacing = 4, Children = { Ui.Label(name, "signal"), number } };
                Grid.SetColumn(cell, index++);
                counters.Children.Add(cell);
            }
            details.Children.Add(counters);
            string requests = report.Requests == 1 ? "1 recorded request" : $"{report.Requests:N0} recorded requests";
            string sessions = report.SessionCount == 1 ? "1 conversation" : $"{report.SessionCount:N0} conversations";
            details.Children.Add(Ui.Label($"{requests}   ·   {sessions}   ·   UTC", "muted"));
            if (report.UnknownUsageRequests > 0)
                details.Children.Add(Ui.Label($"Unknown usage for {Ui.Quantity(report.UnknownUsageRequests, "request")}. Totals include only reported tokens.", "muted"));
            if (estimate != null)
            {
                string label = UsagePricing.Format(estimate.AmountUsd);
                details.Children.Add(Ui.Columns(Ui.Label("Estimated cost", "section"),
                    Ui.Label(estimate.IsPartial ? label + "   ·   partial" : label, "section"), "*,Auto"));
                details.Children.Add(Ui.Label(
                    (estimate.Unpriced is { InputTokens: 0, OutputTokens: 0, CachedTokens: 0 } ? "" : "Unpriced tokens are excluded. ") +
                    "Current USD rates apply throughout. Actual charges can differ.", "muted"));
            }
            if (priceError != null) details.Children.Add(Ui.Label(priceError, "error"));
            if (report.ServiceTiers.Count != 0) details.Children.Add(ServiceTierRows(report.ServiceTiers, names));
            var chartDays = days == 0 ? 14 : days;
            details.Children.Add(Ui.Label($"Daily tokens over the last {chartDays} days", "section"));
            details.Children.Add(DailyChart(today, report.Daily, chartDays));
            if (report.Models.Count > 0) details.Children.Add(Ui.Label("Models", "section"));
            foreach (var model in report.Models.Take(20))
            {
                var price = estimate?.Models.FirstOrDefault(m => m.Model == model.Model);
                var label = model.Model == null ? "Unknown model" : names.Model(model.Model);
                if (price != null) label += "   ·   " + UsagePricing.Format(price.AmountUsd) + (price.IsPartial ? " (partial)" : "");
                details.Children.Add(UsageLine(label, model.Totals));
            }
            if (report.MixtureRoutes.Count > 0)
            {
                details.Children.Add(Ui.Label("Mixture requests by destination", "section"));
                details.Children.Add(Ui.Label("Already included above. Matching model names may use different providers.", "muted"));
                if (labels != null)
                {
                    foreach (var route in report.MixtureRoutes.Take(20))
                    {
                        var name = labels.DescribeRoute(names.Model(route.Model), route.Origin, route.RouteId);
                        details.Children.Add(UsageLine(name, route.Totals));
                        details.Children.Add(Ui.Label($"Requests   {route.Requests:N0}   ·   Unknown usage   {route.UnknownUsageRequests:N0}", "muted"));
                    }
                    if (report.MixtureRoutes.Count > 20)
                        details.Children.Add(Ui.Label("Showing the first 20 destinations.", "muted"));
                }
                else
                {
                    details.Children.Add(Ui.Label("Mixture destinations unavailable. Check your saved preset.", "error"));
                }
            }
            var top = report.Sessions.Where(x => x.Totals is { InputTokens: > 0 } or { OutputTokens: > 0 }).Take(10).ToArray();
            if (top.Length > 0) details.Children.Add(Ui.Label("Most active chats", "section"));
            foreach (var item in top)
            {
                var button = Ui.Button("", (_, _) =>
                {
                    sheet.Close();
                    Run(() => OpenAsync(item.Id));
                }, "row");
                button.Content = UsageLine(names.Title(item.Title), item.Totals);
                details.Children.Add(button);
            }
            if (report.Undated is { InputTokens: > 0 } or { OutputTokens: > 0 })
                details.Children.Add(Ui.Label($"Undated history includes {report.Undated.InputTokens:N0} input and {report.Undated.OutputTokens:N0} output tokens. These totals appear only in All time.", "muted"));
            details.Children.Add(Ui.Label("Token totals use known provider counts. Missing counts can appear as zero. Cached reads can be part of input.", "muted"));
        }

        period.SelectionChanged += async (_, _) =>
        {
            try { await Update(); }
            catch (Exception ex) { sheet.Fail(ex); }
        };
        await Update();
        if (host == _host) await sheet.OpenAsync(this, period, token);
        if (host != _host || token.IsCancellationRequested) return;
        if (route == "context" && chat == _current) await ContextWindowAsync();
        if (route == "insights") await InsightsAsync();
    }

    private static Grid UsageLine(string name, TokenUsage totals)
    {
        var title = Ui.Label(name);
        title.MaxLines = 1;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(title, name);
        return Ui.Columns(title, Ui.Label($"{totals.InputTokens:N0} in   ·   {totals.OutputTokens:N0} out", "muted"), "*,Auto");
    }

    private static StackPanel DailyChart(DateOnly today, IReadOnlyList<DailyUsage> daily, int days)
    {
        var bars = new Grid { Height = 110, ColumnSpacing = 4 };
        var first = today.AddDays(1 - days);
        var usage = daily.Where(d => d.Day >= first && d.Day <= today).ToDictionary(d => d.Day, d => d.Totals);
        var peak = Math.Max(1, usage.Values.Select(t => (double)t.InputTokens + t.OutputTokens).DefaultIfEmpty().Max());
        for (int i = 0; i < days; i++)
        {
            bars.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var date = first.AddDays(i);
            var (input, output, _) = usage.GetValueOrDefault(date) ?? new TokenUsage(0, 0);
            var top = new Border { Height = 104d * output / peak };
            var bottom = new Border { Height = 104d * input / peak };
            top.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Success"));
            bottom.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentInk"));
            var column = new Border
            {
                Child = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Children = { top, bottom } },
                CornerRadius = new(3), ClipToBounds = true
            };
            column.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
            var tip = $"{date:MMM d}   ·   {input:N0} in   ·   {output:N0} out";
            AutomationProperties.SetName(column, tip);
            ToolTip.SetTip(column, tip);
            Grid.SetColumn(column, i);
            bars.Children.Add(column);
        }
        var inputKey = Ui.Label("Input", "muted");
        inputKey.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AccentInk"));
        var outputKey = Ui.Label("Output", "muted");
        outputKey.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("Success"));
        var legend = Ui.Row(inputKey, outputKey);
        legend.HorizontalAlignment = HorizontalAlignment.Center;
        var end = Ui.Label(today.ToString("MMM d"), "signal");
        end.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = new Grid { ColumnDefinitions = new("*,Auto,*") };
        footer.Children.Add(Ui.Label(first.ToString("MMM d"), "signal"));
        Grid.SetColumn(legend, 1);
        footer.Children.Add(legend);
        Grid.SetColumn(end, 2);
        footer.Children.Add(end);
        return new StackPanel
        {
            Spacing = 6, Children = { bars, footer }
        };
    }
}
