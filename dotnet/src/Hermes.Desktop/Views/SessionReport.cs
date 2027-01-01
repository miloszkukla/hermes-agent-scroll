using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Context;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static string CompressionDetail(ContextBreakdown context) =>
        $"{Ui.Quantity(context.ToolCount, "tool")}   ·   {Ui.Quantity(context.ActiveMessages, "active message")}   ·   " +
        $"{Ui.Quantity(context.Compressions, "active summary", "active summaries")}   ·   " +
        $"{Ui.Quantity(context.CompactedMessages, "message")} covered by summaries";

    internal async Task SessionReportAsync(bool status = false)
    {
        var chat = _current;
        if (chat.Remote || chat.IsGroup || chat.ApiManaged || chat.Removed)
            throw new InvalidOperationException("Inspect session usage in a private local chat.");
        var host = _host;
        var id = chat.Id;
        var model = chat.Model;
        var workspace = chat.Workspace;
        var token = _lifetime.Token;
        bool Current() => chat == _current && host == _host && chat.Id == id && chat.Model == model &&
            chat.Workspace == workspace && !chat.Removed && !token.IsCancellationRequested;
        var report = await Task.Run(() => host.InspectSession(id, workspace, model, token, canUseDesktop: true), token);
        if (!Current()) return;

        var sheet = new Sheet(status ? "Session status" : "Chat usage", null, 670, 750);
        var body = sheet.Form.Children;
        string created = report.CreatedAt is { } time ? $"Created {time.UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "New chat";
        body.Add(Ui.Columns(Ui.Label("CURRENT CHAT", "signal"), Ui.Label(created, "muted"), "*,Auto"));
        var modelLabel = Ui.Label(report.Model, "display");
        modelLabel.FontSize = 21;
        modelLabel.MaxLines = 2;
        modelLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(modelLabel, report.Model);
        body.Add(modelLabel);
        body.Add(Ui.Label($"{report.Access}   ·   {Ui.Quantity(report.Messages, "message")}   ·   " +
            $"{Ui.Quantity(report.Requests, "recorded request")}", "muted"));
        bool details = false;
        if (status) ContextSummary();
        body.Add(Ui.Columns(Ui.Label("Recorded usage", "section"), Ui.Label($"{report.Total:N0} tokens", "section"), "*,Auto"));
        body.Add(Metrics(("INPUT", $"{report.Tokens.InputTokens:N0}"), ("OUTPUT", $"{report.Tokens.OutputTokens:N0}"),
            ("CACHED", $"{report.Tokens.CachedTokens:N0}")));
        body.Add(Ui.Label("Cached reads can be part of input. Totals use reported counts only.", "muted"));
        body.Add(Ui.Columns(Ui.Label("Estimated cost", "section"), Ui.Label(report.Cost, "section"), "*,Auto"));
        var notes = new StackPanel { Spacing = 5 };
        foreach (string note in report.Notes) notes.Children.Add(Ui.Label(note, "muted"));
        notes.Children.Add(Ui.Label(SessionReport.Limits, "muted"));
        body.Add(notes);
        if (!status) ContextSummary();

        void ContextSummary()
        {
            if (report.Context is not { ContextMax: > 0 } context)
            {
                body.Add(Ui.Label("Context window and compression details unavailable.", "muted"));
                return;
            }
            body.Add(Ui.Columns(Ui.Label("Context estimate", "section"),
                Ui.Label($"{context.ContextPercent:0.#}% used", "section"), "*,Auto"));
            body.Add(Ui.Label($"{context.ContextUsed:N0} of {context.ContextMax:N0} tokens   ·   " +
                $"{context.Headroom:N0} input space left", "muted"));
            var chart = BudgetBar(context);
            AutomationProperties.SetName(chart, "Estimated token distribution");
            body.Add(chart);
            body.Add(Ui.Label(CompressionDetail(context), "muted"));
            if (context.OverBudget) body.Add(Ui.Label("This chat is over the input budget.", "error"));
            else if (context.ThresholdReached) body.Add(Ui.Label("This chat is at the compression threshold.", "section"));
            sheet.Actions.Children.Insert(0, Ui.Button("Context details", (_, _) => { details = true; sheet.Close(); }, "outline"));
        }

        if (report.Context is { ContextMax: > 0 } budget)
        {
            body.Add(Ui.Label("Estimated token distribution", "section"));
            body.Add(Breakdown(budget.Categories, budget.EstimatedTotal, 16));
            body.Add(Ui.Label($"Output reserve   {budget.OutputReserve:N0}   ·   Automatic compression at {budget.Threshold:N0} tokens", "muted"));
            body.Add(Ui.Label("The estimate excludes unsent drafts. Tokenization and tool overhead can change the final count.", "muted"));
        }
        if (report.Models.Count > 1)
        {
            var models = new StackPanel { Spacing = 8 };
            foreach (var row in report.Models.Take(20))
                models.Children.Add(UsageLine(row.Model ?? "Unknown model", row.Totals));
            if (report.Models.Count > 20) models.Children.Add(Ui.Label($"Showing 20 of {report.Models.Count:N0} model groups.", "muted"));
            body.Add(new Expander
            {
                Header = "Usage by model", HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = models
            });
        }
        if (report.ServiceTiers.Count != 0) body.Add(ServiceTierRows(report.ServiceTiers, null));
        await sheet.OpenAsync(this, token: token);
        if (details && Current()) await ContextWindowAsync(expanded: true, readOnly: true);
    }
}
