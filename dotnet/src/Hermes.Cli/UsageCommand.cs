using System.Globalization;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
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
        var secrets = report.MixtureRoutes.Count == 0 ? [] : MixtureSecrets(_host.Mixtures.Read());
        var mixtureRoutes = VisibleMixtureRoutes(report.MixtureRoutes, secrets);
        string Visible(string value) => secrets.Length == 0 ? value : TerminalText.Visible(value, secrets, 2048);
        string? Model(string? value) => value == null ? null : Visible(value);
        UsageEstimate? estimate = null;
        string? pricingError = null;
        try { estimate = UsagePricing.Estimate(_host.Profile, report); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            pricingError = "Cannot estimate cost. Check pricing.json in this profile.";
        }
        if (_args.Json)
        {
            if (secrets.Length > 0)
            {
                report = report with
                {
                    Models = report.Models.Select(m => m with { Model = Model(m.Model) }).ToArray(),
                    Sessions = report.Sessions.Select(s => s with { Title = Visible(s.Title) }).ToArray()
                };
                if (estimate != null)
                    estimate = estimate with { Models = estimate.Models.Select(m => m with { Model = Model(m.Model) }).ToArray() };
            }
            return Print(new
            {
                report.Totals, report.Undated, report.Requests, report.Daily, report.Models, report.Sessions,
                report.SessionCount, estimate, pricingError, report.UnknownUsageRequests, mixtureRoutes
            }, "");
        }
        static string Tokens(TokenUsage totals) =>
            $"{totals.InputTokens:N0} in  {totals.OutputTokens:N0} out  {totals.CachedTokens:N0} cached";
        var lines = new List<string>
        {
            $"Profile {_host.Profile.Name}    {from?.ToString("yyyy-MM-dd") ?? "earliest"} to {through?.ToString("yyyy-MM-dd") ?? "latest"} UTC",
            $"{report.Requests:N0} requests  {report.SessionCount:N0} sessions  {Tokens(report.Totals)}"
        };
        if (report.UnknownUsageRequests > 0)
            lines.Add($"{report.UnknownUsageRequests:N0} requests with unknown usage. Token and cost totals cover known usage only.");
        if (pricingError != null) lines.Add(pricingError);
        if (estimate != null)
        {
            lines.Add($"Estimated cost  {UsagePricing.Format(estimate.AmountUsd)}" +
                (estimate.IsPartial ? " (partial)" : "") + "  •  Current profile prices in USD");
            if (estimate.IsPartial) lines.Add("Unpriced  " + Tokens(estimate.Unpriced));
        }
        if (report.Undated.InputTokens > 0 || report.Undated.OutputTokens > 0)
            lines.Add("Undated usage " + (from == null && through == null ? "(included)" : "(excluded)") +
                "  " + Tokens(report.Undated));
        if (report.Daily.Count > 0)
        {
            lines.Add("\nBy day");
            lines.AddRange(report.Daily.Take(limit).Select(d => $"{d.Day:yyyy-MM-dd}  {d.Requests:N0} requests  {Tokens(d.Totals)}"));
        }
        if (report.Models.Count > 0)
        {
            lines.Add("\nBy model");
            foreach (var model in report.Models.Take(limit))
            {
                var price = estimate?.Models.FirstOrDefault(m => m.Model == model.Model);
                var label = price == null ? "" : "  " + UsagePricing.Format(price.AmountUsd) + (price.IsPartial ? " (partial)" : "");
                lines.Add($"{Model(model.Model) ?? "(unknown)"}  {model.Requests:N0} requests  {Tokens(model.Totals)}{label}");
            }
        }
        if (mixtureRoutes.Count > 0)
        {
            lines.Add("\nMixture routes (included above)");
            foreach (var route in mixtureRoutes.Take(limit))
                lines.Add($"{MixtureLabel(route.Origin, route.RouteId, route.Model)}  {route.Requests:N0} requests  " +
                    $"{Tokens(route.Totals)}  {route.UnknownUsageRequests:N0} with unknown usage");
        }
        if (report.Sessions.Count > 0)
        {
            lines.Add("\nBy session");
            lines.AddRange(report.Sessions.Take(limit).Select(s =>
                $"{s.Id}  {Visible(s.Title)}{(s.Archived ? " (archived)" : "")}  {s.Requests:N0} requests  {Tokens(s.Totals)}"));
        }
        return Print(report, string.Join('\n', lines));
    }
}
