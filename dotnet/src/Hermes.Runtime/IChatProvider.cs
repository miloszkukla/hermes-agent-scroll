using Hermes.Core;

namespace Hermes.Runtime;

public enum ProviderKind
{
    ChatCompletions,
    Responses,
    Anthropic
}

public sealed record ProviderOptions(
    ProviderKind Kind,
    string BaseUrl,
    string Model,
    string? ApiKey = null,
    int MaxOutputTokens = 4096,
    string? ReasoningEffort = null)
{
    public bool AllowRequestRetries { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<CancellationToken, Task>? BeforeRequestAsync { get; init; }
    public FastModeWindow? FastWindow { get; init; }
    public override string ToString() => $"{Kind} ({Model})";
}

public interface IChatProvider
{
    /// <summary>Streams visible text and returns a single, complete assistant message.</summary>
    Task<ChatMessage> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        Action<string> onText,
        Action<TokenUsage>? onUsage = null,
        CancellationToken cancellationToken = default);
}

public static class ProviderSummary
{
    public static async Task<string> SummarizeAsync(this IChatProvider provider, string instruction,
        Action<TokenUsage>? onUsage, CancellationToken cancellationToken)
    {
        var row = await provider.CompleteAsync([new("user", instruction)], [], _ => { }, onUsage,
            cancellationToken).ConfigureAwait(false);
        if (row.IsError || row.ToolCalls is { Count: > 0 } || string.IsNullOrWhiteSpace(row.Content))
            throw new InvalidDataException("No summary was returned.");
        return row.Content;
    }
}
