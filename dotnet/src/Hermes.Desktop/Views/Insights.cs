using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task InsightsAsync(string? value = null)
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to inspect the local profile.");
        int days = 30;
        if (value is { Length: > 0 } && (!int.TryParse(value, out days) || days is < 1 or > 3650))
            throw new ArgumentException("Enter /insights followed by a number of days from 1 to 3650.");
        var host = _host;
        var sheet = new Sheet("Activity insights", null, 750, 810);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        int sequence = 0;
        var choices = new[] { 7, 30, 90, 365, days }.Distinct().Order().ToArray();
        var period = new ComboBox
        {
            ItemsSource = choices.Select(d => $"Last {Ui.Quantity(d, "day")}").ToArray(),
            SelectedIndex = Array.IndexOf(choices, days), MinWidth = 160
        };
        AutomationProperties.SetName(period, "Insights period");
        var summary = Ui.Label(host.Profile.Name, "section");
        sheet.Form.Children.Add(Ui.Columns(summary, period, "*,Auto"));
        var content = new StackPanel { Spacing = 16 };
        sheet.Form.Children.Add(content);
        async Task RenderAsync()
        {
            int request = ++sequence;
            if (period.SelectedIndex < 0) return;
            int length = choices[period.SelectedIndex];
            var report = await Task.Run(() => host.Insights(length, token: token), token);
            if (sequence != request || token.IsCancellationRequested || host != _host) return;
            var data = report.Activity;
            summary.Text = $"{host.Profile.Name}    ·    {report.From:MMM d, yyyy} – {report.Through:MMM d, yyyy} UTC";
            var body = content.Children;
            body.Clear();
            if (report.Empty)
            {
                body.Add(Ui.Label("No activity in this period.", "section"));
                body.Add(Ui.Label("Start a local chat or select a longer period. This report only covers the current agent.", "muted"));
                return;
            }
            body.Add(Metrics(("ACTIVE DAYS", $"{report.ActiveDays:N0}"), ("MESSAGES", $"{data.Messages:N0}"),
                ("TOOL CALLS", $"{data.ToolCalls:N0}")));
            body.Add(Ui.Columns(Ui.Label("Messages by hour", "section"),
                Ui.Label(report.PeakHour == null ? "UTC" : $"Peak at {report.PeakHour:00}:00 UTC", "muted"), "*,Auto"));
            body.Add(HourlyChart(data.Hours));
            body.Add(Ui.Label($"{Ui.Quantity(data.UserMessages, "user message")}   ·   {Ui.Quantity(data.AssistantMessages, "reply", "replies")}   ·   {Ui.Quantity(data.Sessions, "chat")}", "section"));
            body.Add(Ui.Label($"Current streak   {Ui.Quantity(report.CurrentStreak, "day")}     ·     Longest streak   {Ui.Quantity(report.LongestStreak, "day")}", "muted"));
            foreach (var detail in report.Observations) body.Add(Ui.Label(detail, "muted"));

            if (data.Tools.Count > 0 || data.Skills.Count > 0)
            {
                body.Add(new Separator());
                body.Add(Ui.Columns(RankedActivity("Tools", data.Tools), RankedActivity("Skills", data.Skills)));
                if (data.ToolErrors > 0) body.Add(Ui.Label($"{Ui.Quantity(data.ToolErrors, "tool call")} reported an error.", "muted"));
            }
            if (report.Requests > 0)
            {
                body.Add(new Separator());
                body.Add(Ui.Columns(Ui.Label("Provider usage", "section"),
                    Ui.Label(Ui.Quantity(report.Requests, "metered request"), "muted"), "*,Auto"));
                foreach (var row in report.Models.Take(12)) body.Add(UsageLine(row.Model ?? "Unknown model", row.Totals));
            }
            body.Add(Ui.Label("Counts include saved and archived chats in this profile. Shared branch history is counted in each transcript. Agent tool requests can include denied or unsuccessful actions. Messaging routes have their own activity reports.", "muted"));
        }

        period.SelectionChanged += async (_, _) =>
        {
            try { await RenderAsync(); }
            catch (Exception ex) { if (!token.IsCancellationRequested) sheet.Fail(ex); }
        };
        try
        {
            await RenderAsync();
            if (host == _host) await sheet.OpenAsync(this, period, token);
        }
        finally { await lifetime.CancelAsync(); }
    }

    private static StackPanel RankedActivity(string label, IReadOnlyList<ActivityCount> counts)
    {
        var list = new StackPanel { Spacing = 9, Children = { Ui.Label(label, "section") } };
        if (counts.Count == 0) list.Children.Add(Ui.Label("None recorded", "muted"));
        foreach (var item in counts.Take(8))
        {
            var name = Ui.Label(item.Name);
            name.MaxLines = 1;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(name, item.Name);
            list.Children.Add(Ui.Columns(name, Ui.Label($"{item.Count:N0}", "signal"), "*,Auto"));
        }
        return list;
    }

    private static StackPanel HourlyChart(IReadOnlyList<long> counts)
    {
        var grid = new Grid { Height = 96, ColumnSpacing = 4 };
        var labels = new Grid { ColumnDefinitions = new("*,*,*,*,*,Auto") };
        long maximum = Math.Max(1L, counts.Max());
        for (int hour = 0; hour < counts.Count; hour++)
        {
            var data = new Border
            {
                Height = 96d * counts[hour] / maximum,
                VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new(3)
            };
            data.Bind(Border.BackgroundProperty, new DynamicResourceExtension(counts[hour] == maximum ? "Success" : "AccentInk"));
            var box = new Border { CornerRadius = new(3), Child = data };
            box.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
            string detail = $"{hour:00}:00 UTC   ·   {Ui.Quantity(counts[hour], "message")}";
            ToolTip.SetTip(box, detail);
            AutomationProperties.SetName(box, detail);
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            Grid.SetColumn(box, hour);
            grid.Children.Add(box);
        }
        foreach (int hour in new[] { 0, 5, 10, 15, 20, 23 })
        {
            var label = Ui.Label($"{hour:00}", "signal");
            Grid.SetColumn(label, labels.Children.Count);
            labels.Children.Add(label);
        }
        return new StackPanel { Spacing = 6, Children = { grid, labels } };
    }
}
