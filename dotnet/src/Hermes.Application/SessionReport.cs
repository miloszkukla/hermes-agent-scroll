using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

// This projection contains no transcript, draft, title, provider URL or mixture destination.
// Keep only display-safe model names, after pricing with the exact IDs in the selected ledger.
internal sealed record SessionReport(string? Id, string Model, string Access, DateTimeOffset? CreatedAt,
    int Messages, TokenUsage Tokens, long Requests, long UnknownRequests, string Cost, IReadOnlyList<string> Notes,
    IReadOnlyList<ModelUsage> Models, IReadOnlyList<ServiceTierSummary> ServiceTiers, ContextBreakdown? Context)
{
    internal decimal Total => (decimal)Tokens.InputTokens + Tokens.OutputTokens;
    internal const string Limits = "Provider limits, reset times and actual charges are unavailable offline.";
}

public sealed partial class AgentHost
{
    internal SessionReport InspectSession(string? id, string? workspace, string? selectedModel, CancellationToken token,
        bool canUseDesktop = false)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = id == null ? null : Store.ReadContext(id, false, null, token, privateReport: true);
        var usage = snapshot?.Usage ?? new UsageReport(new(0, 0), new(0, 0), 0, [], [], []);
        bool local = snapshot?.ReportRoute?.Origin.StartsWith("Local GGUF · ", StringComparison.Ordinal) == true;
        var settings = Settings;
        ContextBreakdown? context = null;
        try
        {
            context = snapshot == null ? NewContextBreakdown(workspace, token, canUseDesktop)
                : SnapshotContext(snapshot, token, null, false, canUseDesktop, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            // A missing workspace or unusable tool configuration does not erase the ledger.
        }

        string cost = "Unpriced";
        var notes = new List<string>();
        if (usage.UnknownUsageRequests > 0)
            notes.Add($"Unknown or incomplete usage for {usage.UnknownUsageRequests:N0} of {usage.Requests:N0} recorded requests. Charges may be missing.");
        if (usage.Undated is { InputTokens: > 0 } or { OutputTokens: > 0 })
            notes.Add($"Includes {usage.Undated.InputTokens:N0} input and {usage.Undated.OutputTokens:N0} output tokens without request dates or model attribution.");
        if (usage.Models.Count > 1)
            notes.Add("Totals include multiple model groups.");
        if (local) notes.Add("Local model usage has no provider price in this report.");
        else if (usage.Requests == 0 && usage.Totals is { InputTokens: 0, OutputTokens: 0 })
            notes.Add("No usage recorded yet. Missing counters do not establish zero cost.");
        else
        {
            try
            {
                var estimate = UsagePricing.Estimate(Profile, usage);
                if (estimate == null) notes.Add("No local token prices configured.");
                else
                {
                    cost = UsagePricing.Format(estimate.AmountUsd) + (estimate.IsPartial ? " · partial" : "");
                    if (estimate.Unpriced is { InputTokens: > 0 } or { OutputTokens: > 0 } or { CachedTokens: > 0 })
                        notes.Add($"Unpriced tokens excluded   {estimate.Unpriced.InputTokens:N0} in   ·   {estimate.Unpriced.OutputTokens:N0} out   ·   {estimate.Unpriced.CachedTokens:N0} cached.");
                    if (estimate.AmountUsd != null) notes.Add("Estimated with current local USD prices. Actual charges can differ.");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                notes.Add("Cost unavailable. Check this profile’s token prices.");
            }
        }
        token.ThrowIfCancellationRequested();
        UsageLabels labels;
        try { labels = new(Mixtures.Labels(Mixtures.Read()).Visible); }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { labels = new(null); }
        string model = selectedModel ?? snapshot?.Session.Model ?? settings.Model;
        string access = local ? "Local model · chat only" : settings.Access switch
        {
            AccessMode.Chat => "Chat only", AccessMode.ReadOnly => "Read only", _ => "Ask before changes"
        };
        return new(id, string.IsNullOrWhiteSpace(model) ? "No model selected" : labels.Model(model),
            access, snapshot?.Session.CreatedAt, snapshot?.Session.MessageCount ?? 0,
            usage.Totals, usage.Requests, usage.UnknownUsageRequests, cost, notes.AsReadOnly(),
            usage.Models.Select(item => item with { Model = item.Model == null ? null : labels.Model(item.Model) }).ToArray(),
            usage.ServiceTiers.Select(item => item with { Model = labels.Model(item.Model) }).ToArray(), context);
    }
}
