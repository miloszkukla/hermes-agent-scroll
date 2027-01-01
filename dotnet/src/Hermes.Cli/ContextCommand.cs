using Hermes.Context;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static bool ExpandedContext(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => false,
        "all" or "full" or "details" or "--all" => true,
        _ => throw new ArgumentException("Use context SESSION_ID [--all] or /context [all].")
    };

    private int ContextCommand(CancellationToken token)
    {
        foreach (string key in _args.Keys)
            if (key is not ("home" or "profile" or "quiet" or "json" or "format" or "resume" or "session-id" or
                "continue" or "all" or "archived"))
                throw new ArgumentException($"Unsupported context option --{key}.");
        if (_args.Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Choose text or JSON output for the context report.");
        string? named = _args.Resume ?? _args.Get("session-id");
        if (named != null && _args.At(1) != null || _args.At(3) != null)
            throw new ArgumentException("Choose exactly one conversation with context SESSION_ID [--all].");
        string selector = named ?? _args.Require(1, "Use context SESSION_ID or context latest.");
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        bool expanded = ExpandedContext(_args.At(2)) || _args.Has("all");
        return ShowContext(Resolve(selector, _args.Has("archived")).Id, expanded, token);
    }

    private async Task<int> GatewayContextAsync(Hermes.Gateway.GatewayClient client, string id, CancellationToken token)
    {
        var report = await client.ContextBreakdownAsync(id, token);
        if (report.Categories.Count == 0 || report.ContextMax <= 0)
            return Print(new { available = false, reason = "context_unavailable" },
                "The gateway has no context breakdown yet. Try again after the first turn.");
        RecordContext(id, report);
        return Print(report, _args.Json ? "" : RenderContext(report, expanded: false));
    }

    private int ShowContext(string? id, bool expanded, CancellationToken token, string? workspace = null)
    {
        var report = id == null ? _host.NewContextBreakdown(workspace, token) :
            _args.Command is "chat" or "local" ? _host.PrivateContext(id, token) : _host.ContextBreakdown(id, token);
        RecordContext(id, report);
        return Print(report, _args.Json ? "" : RenderContext(report, expanded));
    }

    private static string CompressionSummary(ContextBreakdown report) =>
        $"{report.ActiveMessages:N0} active messages    {report.Compressions:N0} active summaries    " +
        $"{report.CompactedMessages:N0} messages covered by summaries    {report.ToolCount:N0} tools";

    private static string RenderContext(ContextBreakdown report, bool expanded)
    {
        static char Glyph(string id) => id switch
        {
            "system_prompt" => '■',
            "tool_definitions" => '▣',
            "rules" => '▩',
            "skills" => '▤',
            "mcp" => '▥',
            "subagent_definitions" => '▦',
            "memory" => '▧',
            "conversation" => '▨',
            _ => '▪'
        };

        // Main uses one cell per percent of the window, keeping small categories visible.
        double Percent(int tokens) => report.ContextMax > 0 ? tokens * 100d / report.ContextMax : 0;
        var cells = new string('·', 100).ToCharArray();
        int cursor = 0;
        foreach (var category in report.Categories.Where(item => item.Tokens > 0))
        {
            int length = (int)Math.Clamp(Math.Round(Percent(category.Tokens)), 1, 100);
            int visible = Math.Min(length, 100 - cursor);
            Array.Fill(cells, Glyph(category.Id), cursor, visible);
            cursor += visible;
            if (cursor == 100) break;
        }

        string label = report.ContextEstimated ? "Context estimate" : "Provider context";
        var lines = new List<string>
        {
            $"{label}   {report.ContextUsed:N0} / {report.ContextMax:N0} tokens  ({report.ContextPercent:N1}%)",
            ""
        };
        lines.AddRange(cells.Chunk(20).Select(row => string.Join(" ", row)));
        lines.Add("\nEstimated tokens by category");
        void Row(char glyph, string label, int tokens) =>
            lines.Add($"{glyph} {label,-23} {tokens,10:N0}  {Percent(tokens),5:N1}%");
        foreach (var item in report.Categories)
            Row(Glyph(item.Id), item.Label, item.Tokens);
        Row('·', "Unoccupied window", Math.Max(0, report.ContextMax - report.EstimatedTotal));
        if (report.HasBudgetDetails)
        {
            lines.Add($"\nOutput reserve  {report.OutputReserve:N0}    Input headroom  {report.Headroom:N0}");
            string state = report.OverBudget ? "over budget" : report.ThresholdReached ? "reached" : "below threshold";
            lines.Add($"Compaction threshold  {report.Threshold:N0} tokens  ({state})");
            lines.Add(CompressionSummary(report));
        }
        if (report.PromptEstimated) lines.Add("The system prompt is estimated.");
        if (report.DynamicToolsExcluded) lines.Add("Dynamic tool schemas are excluded from this estimate.");
        if (expanded)
        {
            Details("Messages", report.Messages);
            Details("Toolsets", report.Toolsets);
            Details("Skill index", report.Skills);
        }
        return string.Join('\n', lines);

        void Details(string name, IReadOnlyList<ContextUsageCategory> entries)
        {
            lines.Add("\n" + name);
            if (entries.Count == 0) lines.Add("  No entries");
            foreach (var entry in entries.OrderByDescending(row => row.Tokens).Take(15))
                Row(' ', entry.Label, entry.Tokens);
            if (entries.Count > 15) lines.Add($"  {entries.Count - 15:N0} more entries in JSON");
        }
    }
}
