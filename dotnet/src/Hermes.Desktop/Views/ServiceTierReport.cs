using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static StackPanel ServiceTierRows(IReadOnlyList<ServiceTierSummary> rows, UsageLabels? labels)
    {
        const int limit = 20;
        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(Ui.Columns(Ui.Label("Service tiers", "section"),
            Ui.Label("Included in totals", "muted"), "*,Auto"));
        section.Children.Add(Columns("MODEL", "REQUESTED", "REPORTED", "REQUESTS", heading: true));
        foreach (var row in rows.Take(limit))
        {
            string model = labels?.Model(row.Model) ?? row.Model;
            string reported = row.ReportedTier ?? "Missing";
            var group = new StackPanel { Spacing = 3 };
            group.Children.Add(Columns(model, row.RequestedTier, reported, $"{row.Requests:N0}"));
            var parts = new List<string>();
            if (row.UnknownUsageRequests > 0)
                parts.Add(row.Requests == 1 ? "Usage unknown" : $"Usage unknown for {row.UnknownUsageRequests:N0} of {row.Requests:N0}");
            if (row.Requests > row.UnknownUsageRequests || Known(row.Totals))
                parts.Add(Tokens(row.Totals));
            if (Known(row.Unpriced))
                parts.Add(row.Unpriced == row.Totals ? "Unpriced" : "Unpriced   " + Tokens(row.Unpriced));
            string detail = string.Join("   ·   ", parts);
            group.Children.Add(Ui.Label(detail, "muted"));
            AutomationProperties.SetName(group,
                $"{model}. Requested {row.RequestedTier}. Reported {reported}. {Ui.Quantity(row.Requests, "request")}. {detail}");
            section.Children.Add(group);
        }
        if (rows.Count > limit)
            section.Children.Add(Ui.Label($"Showing {limit} of {rows.Count:N0} groups." +
                (labels == null ? "" : " Use usage --json for all groups."), "muted"));
        return section;

        static bool Known(TokenUsage totals) => totals is not { InputTokens: 0, OutputTokens: 0, CachedTokens: 0 };

        static string Tokens(TokenUsage totals) =>
            $"{totals.InputTokens:N0} in   ·   {totals.OutputTokens:N0} out   ·   {totals.CachedTokens:N0} cached";

        static Grid Columns(string model, string requested, string reported, string requests, bool heading = false)
        {
            var cells = new Grid { ColumnDefinitions = new("1.55*,1.1*,1.1*,1*"), ColumnSpacing = 8 };
            foreach (var text in new[] { model, requested, reported, requests })
            {
                int column = cells.Children.Count;
                var label = Ui.Label(text, heading ? "signal" : null);
                if (!heading && column == 0)
                {
                    label.MaxLines = 1;
                    label.TextTrimming = TextTrimming.CharacterEllipsis;
                    ToolTip.SetTip(label, text);
                }
                if (column == 3) label.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(label, column);
                cells.Children.Add(label);
            }
            return cells;
        }
    }
}
