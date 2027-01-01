namespace Hermes.Context;

/// <summary>A static display label and its estimated token cost. Native categories contain no message text.</summary>
public sealed record ContextUsageCategory(string Id, string Label, int Tokens, string Color);

/// <summary>Estimated occupancy of the active conversation. Lifetime billing totals are deliberately excluded.</summary>
public sealed record ContextBreakdown
{
    public IReadOnlyList<ContextUsageCategory> Categories { get; init; } = [];
    public IReadOnlyList<ContextUsageCategory> Messages { get; init; } = [];
    public IReadOnlyList<ContextUsageCategory> Toolsets { get; init; } = [];
    public IReadOnlyList<ContextUsageCategory> Skills { get; init; } = [];
    public int ContextMax { get; init; }
    public int ContextUsed { get; init; }
    public double ContextPercent { get; init; }
    public int EstimatedTotal { get; init; }
    public bool ContextEstimated { get; init; } = true;
    public string ContextSource { get; init; } = "local_estimate";
    public bool HasBudgetDetails { get; init; } = true;
    public int OutputReserve { get; init; }
    public int InputWindow { get; init; }
    public int Headroom { get; init; }
    public int Threshold { get; init; }
    public int ToolTokens { get; init; }
    public int ToolCount { get; init; }
    public int ActiveMessages { get; init; }
    public int VisibleMessages { get; init; }
    public int Compressions { get; init; }
    public int CompactedMessages { get; init; }
    public bool ThresholdReached { get; init; }
    public bool OverBudget { get; init; }
    public bool DynamicToolsExcluded { get; init; }
    public bool PromptEstimated { get; init; }

    /// <summary>Resolve known display names locally, including when a peer supplies untrusted labels or colors.</summary>
    public static ContextUsageCategory? Category(string id, int tokens) => id switch
    {
        "system_prompt" => new(id, "System prompt", tokens, "#95A1AF"),
        "tool_definitions" => new(id, "Tool definitions", tokens, "#B49AEA"),
        "rules" => new(id, "Project rules", tokens, "#66BB8B"),
        "skills" => new(id, "Skills", tokens, "#E4BC59"),
        "mcp" => new(id, "MCP tools", tokens, "#DD7593"),
        "subagent_definitions" => new(id, "Subagents", tokens, "#69A6E5"),
        "memory" => new(id, "Memory", tokens, "#ED9651"),
        "conversation" => new(id, "Conversation", tokens, "#55BFC8"),
        _ => null
    };
}
