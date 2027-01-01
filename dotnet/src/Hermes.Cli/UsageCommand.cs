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
        UsageEstimate? estimate = null;
        string? pricingError = null;
        try { estimate = UsagePricing.Estimate(_host.Profile, report); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            pricingError = "Cannot estimate cost. Check pricing.json in this profile.";
        }
        if (_args.Json)
            return Print(new
            {
                report.Totals, report.Undated, report.Requests, report.Daily, report.Models, report.Sessions,
                report.SessionCount, estimate, pricingError
            }, "");
        static string Tokens(TokenUsage totals) =>
            $"{totals.InputTokens:N0} in  {totals.OutputTokens:N0} out  {totals.CachedTokens:N0} cached";
        var lines = new List<string>
        {
            $"Profile {_host.Profile.Name}    {from?.ToString("yyyy-MM-dd") ?? "earliest"} to {through?.ToString("yyyy-MM-dd") ?? "latest"} UTC",
            $"{report.Requests:N0} requests  {report.SessionCount:N0} sessions  {Tokens(report.Totals)}"
        };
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
                lines.Add($"{model.Model ?? "(unknown)"}  {model.Requests:N0} requests  {Tokens(model.Totals)}{label}");
            }
        }
        if (report.Sessions.Count > 0)
        {
            lines.Add("\nBy session");
            lines.AddRange(report.Sessions.Take(limit).Select(s =>
                $"{s.Id}  {s.Title}{(s.Archived ? " (archived)" : "")}  {s.Requests:N0} requests  {Tokens(s.Totals)}"));
        }
        return Print(report, string.Join('\n', lines));
    }
}
