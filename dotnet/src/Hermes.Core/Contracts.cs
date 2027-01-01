namespace Hermes.Core;

public sealed record ToolCall(string Id, string Name, string Arguments);

public sealed record ToolDefinition(string Name, string Description, string ParametersJson);

public sealed record ToolResult(string Content, bool IsError = false, IReadOnlyList<ChatAttachment>? Attachments = null);

public sealed record ApprovalRequest(string ToolName, string Description, string Details);

public delegate Task<bool> ApprovalHandler(ApprovalRequest request, CancellationToken cancellationToken);

public sealed record ChatAttachment(string Name, string MediaType, string DataBase64);

public sealed record ChatMessage(
    string Role,
    string Content,
    IReadOnlyList<ToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null,
    bool IsError = false,
    long Sequence = 0,
    DateTimeOffset? Timestamp = null,
    IReadOnlyList<ChatAttachment>? Attachments = null,
    string? Reasoning = null);

public sealed record ServiceTierUsage(string Requested, string? Reported, bool UnknownUsage = false);

public sealed record TokenUsage(long InputTokens, long OutputTokens, long CachedTokens = 0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ServiceTierUsage? Tier { get; init; }
}
