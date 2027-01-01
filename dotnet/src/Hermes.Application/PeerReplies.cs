using Hermes.Context;
using Hermes.Core;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    /// <summary>One text-only reply. The peer server owns its history and authorization.</summary>
    public async Task<string> ReplyToPeerAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken,
        Preferences? expectedSettings = null)
    {
        Pause.EnsureRunning();
        return await ReplyToAdmittedPeerAsync(messages, cancellationToken, expectedSettings).ConfigureAwait(false);
    }

    internal async Task<string> ReplyToAdmittedPeerAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken,
        Preferences? expectedSettings = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (messages.Count is 0 or > 256 || messages[^1].Role != "user")
            throw new ArgumentException("Supply a bounded conversation ending in a user message.");
        var provider = Provider(null, out var settings, out var secrets);
        if (expectedSettings != null && settings with { LastSession = expectedSettings.LastSession } != expectedSettings)
            throw new InvalidOperationException("The selected agent configuration changed. Reconnect this peer.");
        var request = new List<ChatMessage>(messages.Count);
        int remaining = 512 * 1024;
        foreach (var message in messages)
        {
            if (message.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(message.Content) ||
                message.Content.Length > remaining || message.ToolCalls?.Count > 0 || message.ToolCallId != null ||
                message.ToolName != null || message.Attachments?.Count > 0 || message.Reasoning != null || message.IsError)
                throw new ArgumentException("Peers can exchange user and assistant text only.");
            remaining -= message.Content.Length;
            request.Add(new(message.Role, SecretRedactor.Redact(message.Content, secrets)));
        }
        if (ContextCompressor.EstimateTokens(request) > settings.ContextWindow - settings.OutputTokens)
            throw new ArgumentException("The peer conversation exceeds the model context window.");
        var result = await provider.CompleteAsync(request, [], _ => { }, cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Role != "assistant" || result.IsError || result.ToolCalls?.Count > 0 || string.IsNullOrWhiteSpace(result.Content))
            throw new InvalidOperationException("The model did not return a text reply.");
        return SecretRedactor.Redact(result.Content, secrets);
    }
}
