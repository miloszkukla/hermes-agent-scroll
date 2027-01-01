using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hermes.Context;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void ShowContext(object? sender, RoutedEventArgs e) => Run(ContextWindowAsync);

    private static Grid Metrics(params (string Label, string Value)[] values)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        foreach (var (label, value) in values)
        {
            var number = Ui.Label(value);
            number.FontSize = 21;
            number.FontWeight = FontWeight.SemiBold;
            var panel = new StackPanel { Spacing = 5, Children = { Ui.Label(label, "signal"), number } };
            var box = new Border { CornerRadius = new(7), Padding = new(12, 10), Child = panel };
            box.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
            Grid.SetColumn(box, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            grid.Children.Add(box);
        }
        return grid;
    }

    private static StackPanel Breakdown(IReadOnlyList<ContextUsageCategory> parts, int total, int limit)
    {
        var rows = new StackPanel { Spacing = 9 };
        int used = 0;
        foreach (var part in parts.Where(p => p.Tokens > 0).Take(limit))
        {
            var color = Color.TryParse(part.Color, out var shade) ? shade : Color.Parse("#95A1AF");
            var dot = new Border
            {
                Width = 10, Height = 10, CornerRadius = new(5), Background = new SolidColorBrush(color),
                VerticalAlignment = VerticalAlignment.Center
            };
            var number = Ui.Label($"{part.Tokens:N0}");
            number.FontFamily = Ui.Font("MonoFont");
            number.HorizontalAlignment = HorizontalAlignment.Right;
            var percent = Ui.Label($"{100d * part.Tokens / Math.Max(1, total):0.#}%", "muted");
            percent.HorizontalAlignment = HorizontalAlignment.Right;
            rows.Children.Add(Ui.Columns(Ui.Columns(dot, Ui.Label(part.Label), "Auto,*"),
                Ui.Columns(number, percent, "*,64"), "*,162"));
            used++;
        }
        if (parts.Count(p => p.Tokens > 0) > used)
            rows.Children.Add(Ui.Label($"Showing the first {used:N0} entries.", "muted"));
        if (used == 0) rows.Children.Add(Ui.Label("No tokens recorded for this section.", "muted"));
        return rows;
    }

    private static Grid BudgetBar(ContextBreakdown report)
    {
        var chart = new Grid { Height = 16, ColumnSpacing = 1 };
        void Part(string label, long tokens, string? color)
        {
            if (tokens <= 0) return;
            var bar = new Border { CornerRadius = new(2) };
            if (Color.TryParse(color ?? "", out var shade)) bar.Background = new SolidColorBrush(shade);
            else bar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Stroke"));
            string detail = $"{label} · {tokens:N0} tokens";
            ToolTip.SetTip(bar, detail);
            AutomationProperties.SetName(bar, detail);
            Grid.SetColumn(bar, chart.ColumnDefinitions.Count);
            chart.ColumnDefinitions.Add(new ColumnDefinition(tokens, GridUnitType.Star));
            chart.Children.Add(bar);
        }
        foreach (var item in report.Categories) Part(item.Label, item.Tokens, item.Color);
        long total = report.Categories.Sum(item => (long)item.Tokens);
        Part("Other context", report.ContextUsed - total, "#95A1AF");
        Part("Remaining window", report.ContextMax - Math.Max(total, report.ContextUsed), null);
        return chart;
    }

    internal Task ContextWindowAsync() => ContextWindowAsync(expanded: false, readOnly: false);

    private async Task ContextWindowAsync(bool expanded, bool readOnly)
    {
        var chat = _current;
        var host = _host;
        var gateway = _gateway;
        var token = _lifetime.Token;
        if (chat.IsGroup)
        {
            await ShowTextAsync("Group context", "Each participant has its own conversation and context window. Open a one-to-one chat to inspect its budget.");
            return;
        }
        string? id = chat.Id;
        string? workspace = chat.Workspace;
        ContextBreakdown report;
        if (chat.Remote)
        {
            if (gateway == null || id == null)
                throw new InvalidOperationException("Open a connected conversation to inspect its context.");
            report = await gateway.ContextBreakdownAsync(id, token);
        }
        else
        {
            if (readOnly && chat.ApiManaged) throw new InvalidOperationException("Inspect context in a private local chat.");
            bool usePrivateContext = !chat.ApiManaged;
            report = await Task.Run(() => id == null
                ? host.NewContextBreakdown(workspace, token, canUseDesktop: true)
                : usePrivateContext ? host.PrivateContext(id, token, canUseDesktop: true)
                : host.ContextBreakdown(id, token, canUseDesktop: true), token);
        }
        if (host != _host || chat != _current || gateway != _gateway || id != chat.Id || token.IsCancellationRequested) return;
        if (report.ContextMax <= 0)
        {
            await ShowTextAsync("Context window", "The gateway has not reported its context window yet. Try again after a completed turn.");
            return;
        }
        var sheet = new Sheet("Context window", null, 670, 750);
        var body = sheet.Form.Children;
        string source = report.ContextEstimated ? "ESTIMATE" : "REPORTED";
        body.Add(Ui.Columns(Ui.Label($"{source}  //  {(chat.Remote ? "GATEWAY" : "THIS DEVICE")}", "signal"),
            Ui.Label($"{report.ContextPercent:0.#}% used", "section"), "*,Auto"));
        var occupancy = Ui.Label($"{report.ContextUsed:N0} of {report.ContextMax:N0} tokens");
        occupancy.FontWeight = FontWeight.SemiBold;
        occupancy.FontSize = 20;
        body.Add(occupancy);
        body.Add(BudgetBar(report));
        if (report.HasBudgetDetails)
        {
            body.Add(Metrics(("INPUT SPACE LEFT", $"{report.Headroom:N0}"),
                ("OUTPUT RESERVE", $"{report.OutputReserve:N0}"), ("COMPACT AT", $"{report.Threshold:N0}")));
            if (report.OverBudget)
                body.Add(Ui.Label("The active context exceeds the input budget. Compact this chat or start a new one.", "error"));
            else if (report.ThresholdReached)
                body.Add(Ui.Label("This chat is at the automatic compression threshold.", "section"));
        }
        body.Add(Ui.Label("Estimated token distribution", "section"));
        body.Add(Breakdown(report.Categories, report.EstimatedTotal, 16));
        if (report.HasBudgetDetails)
        {
            body.Add(Ui.Label(CompressionDetail(report), "muted"));
            void AddDetails(string label, IReadOnlyList<ContextUsageCategory> parts)
            {
                if (parts.Count == 0) return;
                body.Add(new Expander
                {
                    Header = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = Breakdown(parts, report.EstimatedTotal, 40), IsExpanded = expanded
                });
            }
            AddDetails("Tools by group", report.Toolsets);
            AddDetails("Messages", report.Messages);
            AddDetails("Skills", report.Skills);
        }
        if (report.PromptEstimated)
            body.Add(Ui.Label("The opening prompt is provisional. This estimate skips unread project instruction files.", "muted"));
        if (report.DynamicToolsExcluded)
            body.Add(Ui.Label("MCP discovery is skipped, so its tools can add to this estimate.", "muted"));
        body.Add(Ui.Label("This view excludes unsent drafts. Tokenization and provider overhead can change the final count. Usage totals cover earlier requests too.", "muted"));
        bool compact = false;
        if (!readOnly && !chat.Remote && !chat.RunsLocalModel && id != null && !chat.Busy && chat.HasComposer)
        {
            sheet.Actions.Children.Insert(0, Ui.Button("Compress context", (_, _) =>
            {
                compact = true;
                sheet.Close();
            }, "outline"));
        }
        await sheet.OpenAsync(this, token: token);
        if (!compact || chat != _current || host != _host || chat.Id != id || token.IsCancellationRequested) return;
        if (await ConfirmAsync("Compress context?", $"Send earlier messages to {host.Settings.BaseUrl} for a summary? This can incur a separate charge. The original transcript stays in this profile.", "Compress") && chat == _current)
            await CompressAsync(null);
    }
}
