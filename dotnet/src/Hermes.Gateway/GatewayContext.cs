using System.Text.Json;
using Hermes.Context;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    /// <summary>Read the owner's current context estimate. No transcript, path or prompt text is retained.</summary>
    public async Task<ContextBreakdown> ContextBreakdownAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId.Length > 256 || sessionId.Any(char.IsControl))
            throw new ArgumentException("Invalid gateway session ID.", nameof(sessionId));
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var data = await connection.RequestAsync("session.context_breakdown", new { session_id = sessionId },
            cancellationToken).ConfigureAwait(false);
        if (connection != _connection) throw new IOException("Gateway changed while reading session context.");
        try
        {
            if (data.Get("session_id").ValueKind != JsonValueKind.Undefined && data.String("session_id") != sessionId ||
                data.Get("profile_id").ValueKind != JsonValueKind.Undefined && data.String("profile_id") != ProfileId)
                throw new InvalidDataException("Context report belongs to a different gateway session or profile.");
            return GatewayContext.Parse(data, _contextBudget);
        }
        catch (InvalidOperationException)
        {
            // JsonElement can defer checking a string's Unicode escapes until the first read.
            throw new InvalidDataException("Invalid gateway context report.");
        }
    }
}

internal static class GatewayContext
{
    static InvalidDataException Invalid() => new("Invalid gateway context report.");

    static void CheckObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (names.Count >= 32 || field.Name.Length > 64 || !names.Add(field.Name)) throw Invalid();
    }

    static int Number(JsonElement data, string key) =>
        data.Get(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var count) && count >= 0
            ? count : throw Invalid();

    static bool Flag(JsonElement data, string key) => data.Get(key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Invalid()
    };

    internal static ContextBreakdown Parse(JsonElement data, bool allowBudget)
    {
        CheckObject(data);
        var rows = data.Get("categories");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 8) throw Invalid();
        var categories = new List<ContextUsageCategory>();
        foreach (var row in rows.EnumerateArray())
        {
            CheckObject(row);
            if (row.String("id") is not { Length: > 0 and <= 64 } id || categories.Any(c => c.Id == id) ||
                row.String("color") is not { Length: <= 128 } || row.String("label") is not { Length: <= 256 })
                throw Invalid();
            // Upstream colors may be CSS variables. Resolve the labels and palette locally.
            categories.Add(ContextBreakdown.Category(id, Number(row, "tokens")) ?? throw Invalid());
        }

        var maximum = Number(data, "context_max");
        var used = Number(data, "context_used");
        var total = Number(data, "estimated_total");
        var source = data.String("context_source");
        var percent = data.Get("context_percent");
        if (source is not ("local_estimate" or "provider_usage" or "provider_usage_plus_estimate") ||
            percent.ValueKind != JsonValueKind.Number || !percent.TryGetDouble(out var ratio) ||
            !double.IsFinite(ratio) || ratio is < 0 or > 100 || maximum > 0 && used > maximum ||
            total != categories.Sum(c => (long)c.Tokens))
            throw Invalid();

        // The last measured prompt can differ from the estimated category sum. A cold
        // upstream owner can also report a reading with no known window or categories.
        var report = new ContextBreakdown
        {
            Categories = categories, ContextMax = maximum, ContextUsed = used, ContextPercent = ratio,
            EstimatedTotal = total, ContextEstimated = Flag(data, "context_estimated"), ContextSource = source,
            HasBudgetDetails = false
        };
        var budget = data.Get("budget");
        if (budget.ValueKind == JsonValueKind.Undefined) return report;
        if (!allowBudget) throw Invalid();
        CheckObject(budget);
        if (maximum == 0 || !report.ContextEstimated || source != "local_estimate" ||
            used != Math.Min(total, maximum) || ratio != Math.Round(100d * used / maximum))
            throw Invalid();
        // The native budget retains estimate overflow so an oversized prompt can be diagnosed.
        var detailed = report with
        {
            HasBudgetDetails = true, ContextUsed = total, ContextPercent = Math.Round(100d * total / maximum, 1),
            OutputReserve = Number(budget, "output_reserve"), InputWindow = Number(budget, "input_window"),
            Headroom = Number(budget, "headroom"), Threshold = Number(budget, "threshold"),
            ToolTokens = Number(budget, "tool_tokens"), ToolCount = Number(budget, "tool_count"),
            ActiveMessages = Number(budget, "active_messages"), VisibleMessages = Number(budget, "visible_messages"),
            Compressions = Number(budget, "compressions"), CompactedMessages = Number(budget, "compacted_messages"),
            ThresholdReached = Flag(budget, "threshold_reached"), OverBudget = Flag(budget, "over_budget"),
            DynamicToolsExcluded = Flag(budget, "dynamic_tools_excluded"), PromptEstimated = Flag(budget, "prompt_estimated")
        };
        if ((long)detailed.InputWindow + detailed.OutputReserve != maximum ||
            detailed.Headroom != Math.Max(0, detailed.InputWindow - total) || detailed.Threshold < 1 ||
            detailed.Threshold > detailed.InputWindow || detailed.OverBudget != (total > detailed.InputWindow) ||
            detailed.ThresholdReached != (total >= detailed.Threshold) ||
            detailed.ToolCount > detailed.ToolTokens ||
            detailed.ToolTokens != categories.Where(c => c.Id is "tool_definitions" or "mcp" or "subagent_definitions")
                .Sum(c => c.Tokens))
            throw Invalid();
        return detailed;
    }
}
