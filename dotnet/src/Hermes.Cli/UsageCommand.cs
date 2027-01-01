using System.Globalization;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string ReportArgumentsRefusal = "Use /status or /usage without arguments. Reports are read only.";

    private int Usage()
    {
        DateOnly? Date(string name)
        {
            if (_args.Get(name) is not { } raw)
                return null;
            return DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
                ? value : throw new ArgumentException($"Supply --{name} in YYYY-MM-DD format.");
        }

        var from = Date("from");
        var through = Date("through");
        if (from > through)
            throw new ArgumentException("--from must precede or equal --through.");
        int limit = _args.Number("limit") ?? 12;
        var report = _host.Store.Usage(from, through);
        var labels = ReadUsageLabels(out var secrets);
        var mixtureRoutes = secrets == null
            ? report.MixtureRoutes.Select(row => row with { Model = "Model withheld", Origin = "", RouteId = "" }).ToArray()
            : VisibleMixtureRoutes(report.MixtureRoutes, secrets, labels);
        var serviceTiers = report.ServiceTiers.Select(row => row with { Model = labels.Model(row.Model) }).ToArray();
        string? Model(string? value) => value == null ? null : labels.Model(value);
        UsageEstimate? estimate = null;
        string? pricingError = null;
        try { estimate = UsagePricing.Estimate(_host.Profile, report); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            pricingError = "Cannot estimate cost. Check pricing.json in this profile.";
        }
        if (_args.Json)
        {
            report = report with
            {
                Models = report.Models.Select(m => m with { Model = Model(m.Model) }).ToArray(),
                Sessions = report.Sessions.Select(s => s with { Title = labels.Title(s.Title) }).ToArray()
            };
            if (estimate != null)
                estimate = estimate with { Models = estimate.Models.Select(m => m with { Model = Model(m.Model) }).ToArray() };
            return Print(new
            {
                report.Totals, report.Undated, report.Requests, report.Daily, report.Models, report.Sessions,
                report.SessionCount, estimate, pricingError, report.UnknownUsageRequests, mixtureRoutes, serviceTiers
            }, "");
        }
        var lines = new List<string>
        {
            $"Profile {_host.Profile.Name}    {from?.ToString("yyyy-MM-dd") ?? "earliest"} to {through?.ToString("yyyy-MM-dd") ?? "latest"} UTC",
            $"{RequestCount(report.Requests)}  {report.SessionCount:N0} {(report.SessionCount == 1 ? "session" : "sessions")}  {Tokens(report.Totals)}"
        };
        if (report.UnknownUsageRequests > 0)
            lines.Add($"{RequestCount(report.UnknownUsageRequests)} with unknown usage. Token totals include reported counts only.");
        if (pricingError != null) lines.Add(pricingError);
        if (estimate != null)
        {
            lines.Add($"Estimated cost  {UsagePricing.Format(estimate.AmountUsd)}" +
                (estimate.IsPartial ? " (partial)" : "") + "  •  Current profile prices in USD. Actual charges can differ.");
            if (estimate.IsPartial && estimate.Unpriced is not { InputTokens: 0, OutputTokens: 0, CachedTokens: 0 })
                lines.Add("Unpriced  " + Tokens(estimate.Unpriced));
        }
        if (report.Undated.InputTokens > 0 || report.Undated.OutputTokens > 0)
            lines.Add("Undated usage " + (from == null && through == null ? "(included)" : "(excluded)") +
                "  " + Tokens(report.Undated));
        if (report.Daily.Count > 0)
        {
            lines.Add("\nBy day");
            lines.AddRange(report.Daily.Take(limit).Select(d => $"{d.Day:yyyy-MM-dd}  {RequestCount(d.Requests)}  {Tokens(d.Totals)}"));
        }
        if (report.Models.Count > 0)
        {
            lines.Add("\nBy model");
            foreach (var model in report.Models.Take(limit))
            {
                var price = estimate?.Models.FirstOrDefault(m => m.Model == model.Model);
                var label = price == null ? "" : "  " + UsagePricing.Format(price.AmountUsd) + (price.IsPartial ? " (partial)" : "");
                lines.Add($"{Model(model.Model) ?? "(unknown)"}  {RequestCount(model.Requests)}  {Tokens(model.Totals)}{label}");
            }
        }
        if (serviceTiers.Length > 0)
            lines.Add(ServiceTierText(serviceTiers, limit));
        if (mixtureRoutes.Count > 0)
        {
            lines.Add("\nMixture routes (included above)");
            foreach (var route in mixtureRoutes.Take(limit))
                lines.Add($"{MixtureLabel(route.Origin, route.RouteId, route.Model)}  {RequestCount(route.Requests)}  " +
                    $"{Tokens(route.Totals)}  {route.UnknownUsageRequests:N0} with unknown usage");
        }
        if (report.Sessions.Count > 0)
        {
            lines.Add("\nBy session");
            lines.AddRange(report.Sessions.Take(limit).Select(s =>
                $"{s.Id}  {labels.Title(s.Title)}{(s.Archived ? " (archived)" : "")}  {RequestCount(s.Requests)}  {Tokens(s.Totals)}"));
        }
        return Print(report, string.Join('\n', lines));
    }

    private UsageLabels ReadUsageLabels(out string[]? secrets)
    {
        try
        {
            var preset = _host.Mixtures.Read();
            var labels = _host.Mixtures.Labels(preset);
            var known = MixtureSecrets(preset);
            secrets = known;
            return new(value => TerminalText.Visible(labels.Visible(value), known, 2048));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            secrets = null;
            return new(null);
        }
    }

    private static string Tokens(TokenUsage totals) =>
        $"{totals.InputTokens:N0} in  {totals.OutputTokens:N0} out  {totals.CachedTokens:N0} cached";

    private static string RequestCount(long value) => value == 1 ? "1 request" : $"{value:N0} requests";

    private static string ServiceTierText(IReadOnlyList<ServiceTierSummary> tiers, int limit)
    {
        var lines = new List<string> { "\nService tiers (included above)" };
        foreach (var row in tiers.Take(limit))
        {
            string reported = row.ReportedTier == null ? "no tier reported" : $"reported {row.ReportedTier}";
            string unknown = row.UnknownUsageRequests == 0 ? "" : $"  {row.UnknownUsageRequests:N0} with unknown usage";
            lines.Add($"{row.Model}  requested {row.RequestedTier}  {reported}  {RequestCount(row.Requests)}{unknown}");
            if (row.UnknownUsageRequests == row.Requests && row.Totals is { InputTokens: 0, OutputTokens: 0, CachedTokens: 0 })
                continue;
            string price = row.Unpriced is { InputTokens: 0, OutputTokens: 0, CachedTokens: 0 } ? "" :
                row.Unpriced == row.Totals ? "  •  unpriced" : $"  •  unpriced {Tokens(row.Unpriced)}";
            lines.Add($"  {Tokens(row.Totals)}{price}");
        }
        if (tiers.Count > limit) lines.Add($"Showing {limit:N0} of {tiers.Count:N0} tier groups.");
        return string.Join('\n', lines);
    }

    private void ShowSessionReport(string? id, string? workspace, string? model, bool status, CancellationToken token)
    {
        var report = _host.InspectSession(id, workspace, model, token);
        string title = report.Id == null ? "New chat" : "Session " + report.Id;
        output.WriteLine($"{title}   •   {report.Messages:N0} messages");
        output.WriteLine($"Model   {report.Model}   •   {report.Access}");
        if (report.CreatedAt is { } created) output.WriteLine($"Created   {created.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        if (status) output.WriteLine(Clean(PauseText(_host.Pause.Read())));
        output.WriteLine($"Recorded usage   {RequestCount(report.Requests)}   •   {report.Total:N0} total tokens");
        output.WriteLine(Tokens(report.Tokens) + "   •   cached reads may be part of input");
        output.WriteLine("Estimated cost   " + report.Cost);
        foreach (string note in report.Notes) output.WriteLine(note);
        if (report.Models.Count > 1)
        {
            foreach (var row in report.Models.Take(12))
                output.WriteLine($"  {row.Model ?? "(unknown model)"}   {RequestCount(row.Requests)}   {Tokens(row.Totals)}");
            if (report.Models.Count > 12) output.WriteLine($"Showing 12 of {report.Models.Count:N0} model groups.");
        }
        if (report.ServiceTiers.Count > 0) output.WriteLine(ServiceTierText(report.ServiceTiers, 12));
        if (report.Context is { ContextMax: > 0 } context)
        {
            RecordContext(id, context);
            output.WriteLine($"Context estimate   {context.ContextUsed:N0} / {context.ContextMax:N0} tokens  ({context.ContextPercent:N1}%)");
            output.WriteLine($"Input headroom   {context.Headroom:N0}   •   Output reserve   {context.OutputReserve:N0}");
            output.WriteLine(CompressionSummary(context));
            output.WriteLine("Estimated tokens by category   " + string.Join("   •   ",
                context.Categories.Where(item => item.Tokens > 0).Select(item => $"{item.Label} {item.Tokens:N0}")));
            output.WriteLine("Use /context all for the detailed estimate. Unsent drafts are excluded.");
        }
        else output.WriteLine("Context window and compression details unavailable.");
        output.WriteLine(SessionReport.Limits);
    }
}
