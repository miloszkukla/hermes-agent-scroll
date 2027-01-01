using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>Runs a turn against an already committed prompt and its canonical history.</summary>
public sealed class AgentLoop(IChatProvider provider)
{
    /// <summary>
    /// When provided, commit persists each new row and returns its assigned sequence before publish.
    /// Otherwise publish must finish the durable write. Both may run during cancellation.
    /// </summary>
    public async Task<ChatMessage> RunAsync(
        IReadOnlyList<ChatMessage> history,
        IReadOnlyList<ToolDefinition> tools,
        Func<ToolCall, CancellationToken, Task<ToolResult>> executeTool,
        Func<ChatMessage, Task> publish,
        Action<string> onText,
        Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>>? selectContext = null,
        Action<TokenUsage>? onUsage = null,
        int maxIterations = 25,
        CancellationToken cancellationToken = default,
        Func<ChatMessage, Task<ChatMessage>>? commit = null,
        TurnSteering? steering = null,
        Action? onWrapUp = null)
    {
        using var inbox = steering;
        using var replay = new ToolReplay();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIterations);
        var transcript = history.ToList();
        var availableTools = tools.ToArray();
        var allowedNames = availableTools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var ids = history.SelectMany(message => message.ToolCalls ?? []).Select(call => call.Id).ToHashSet();
        int invalidBatches = 0;
        var guard = new ToolLoopGuard();

        async Task CommitAsync(ChatMessage row)
        {
            if (commit != null)
                row = await commit(row).ConfigureAwait(false);
            await publish(row).ConfigureAwait(false);
            transcript.Add(row);
        }

        async Task CommitInputAsync(string text, Action<ChatMessage> acknowledge)
        {
            var row = new ChatMessage("user", text);
            if (commit != null)
            {
                row = await commit(row).ConfigureAwait(false);
                // A failed viewer must not make an already saved input look undelivered.
                acknowledge(row);
            }
            await publish(row).ConfigureAwait(false);
            if (commit == null) acknowledge(row);
            transcript.Add(row);
        }

        for (int round = 0; ; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool wrapUp = round == maxIterations || invalidBatches >= 3;
            if (wrapUp) onWrapUp?.Invoke();
            if (inbox != null)
                await inbox.DrainAsync(CommitInputAsync, cancellationToken, finalRound: wrapUp).ConfigureAwait(false);
            IReadOnlyList<ChatMessage> request = transcript.ToArray();
            if (selectContext != null)
                request = await selectContext(request, cancellationToken).ConfigureAwait(false);

            request = guard.Prepare(request);
            if (wrapUp)
                request = [.. request, new("user", "Tool use has ended for this turn. Summarize progress and any remaining work without calling another tool.")];

            var reply = await CompleteAsync(request, wrapUp ? [] : availableTools, onText, onUsage, CommitAsync, replay, cancellationToken).ConfigureAwait(false);
            if (reply.Role != "assistant")
                throw new InvalidDataException("A provider reply must have the assistant role.");
            if (reply.ToolCalls is not { Count: > 0 } emitted)
            {
                if (string.IsNullOrWhiteSpace(reply.Content))
                    throw new InvalidDataException("The model returned no visible response.");
                inbox?.MarkFinalAnswer();
                await CommitAsync(reply).ConfigureAwait(false);
                if (inbox != null && await inbox.DrainAsync(CommitInputAsync, cancellationToken, finishIfEmpty: true).ConfigureAwait(false))
                    continue;
                return transcript[^1];
            }

            if (wrapUp)
                throw new InvalidOperationException("The model continued requesting tools after the turn limit.");

            var calls = NormalizeCalls(emitted, ids, allowedNames);
            // Persistence must succeed before the first potentially irreversible effect.
            await CommitAsync(reply with { ToolCalls = calls.Select(c => c.Call).ToArray() }).ConfigureAwait(false);
            bool anyValid = false;
            foreach (var (call, key, validation) in calls)
            {
                anyValid |= validation == null;
                var error = validation ?? guard.Before(key, request);
                var result = error ?? await InvokeAsync(call, executeTool, cancellationToken).ConfigureAwait(false);
                if (error == null)
                    guard.Record(key, call.Id, result);
                await CommitAsync(new("tool", result.Content, ToolCallId: call.Id, ToolName: call.Name,
                    IsError: result.IsError, Attachments: result.Attachments)).ConfigureAwait(false);
            }
            // Even when cancelled, every persisted assistant call gets a matching result.
            cancellationToken.ThrowIfCancellationRequested();
            invalidBatches = anyValid ? 0 : invalidBatches + 1;
        }
    }

    private async Task<ChatMessage> CompleteAsync(
        IReadOnlyList<ChatMessage> request,
        IReadOnlyList<ToolDefinition> tools,
        Action<string> onText,
        Action<TokenUsage>? onUsage,
        Func<ChatMessage, Task> publish,
        ToolReplay replay,
        CancellationToken cancellationToken)
    {
        var visible = new StringBuilder();
        void Append(string text)
        {
            visible.Append(text);
            onText(text);
        }

        try
        {
            var generation = provider switch
            {
                HttpChatProvider http => http.CompleteObservedAsync(request, tools, Append, onUsage, cancellationToken, null, replay),
                FallbackChatProvider chain => chain.CompleteWithReplayAsync(request, tools, Append, onUsage, cancellationToken, replay),
                _ => provider.CompleteAsync(request, tools, Append, onUsage, cancellationToken)
            };
            return await generation.ConfigureAwait(false);
        }
        catch when (visible.Length > 0)
        {
            await publish(new("assistant", visible.ToString(), IsError: true)).ConfigureAwait(false);
            throw;
        }
    }

    private readonly record struct PreparedCall(ToolCall Call, ToolLoopGuard.Key Key, ToolResult? Error);

    private static List<PreparedCall> NormalizeCalls(IReadOnlyList<ToolCall> emitted, HashSet<string> ids,
        HashSet<string> allowedNames)
    {
        var calls = new List<PreparedCall>(emitted.Count);
        var seen = new HashSet<(string Name, string Arguments, bool Valid)>();
        foreach (var call in emitted)
        {
            string args = string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments;
            var validation = ValidateCall(call with { Arguments = args }, allowedNames, out var key);
            if (!seen.Add(validation == null ? (key.Name, key.Arguments, true) : (call.Name, args, false)))
                continue;
            string id = call.Id;
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
            {
                id = "call_" + Guid.NewGuid().ToString("N");
                ids.Add(id);
            }
            calls.Add(new(call with { Id = id, Arguments = args }, key, validation));
        }
        return calls;
    }

    private static ToolResult? ValidateCall(ToolCall call, HashSet<string> allowedNames, out ToolLoopGuard.Key key)
    {
        key = default;
        if (!allowedNames.Contains(call.Name))
            return new("Unknown or disabled tool. Use one of the tools offered in this request.", true);
        try
        {
            using var json = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                key = ToolLoopGuard.Key.From(call, json.RootElement);
                return null;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Complete the tool pair so the model can repair malformed arguments.
        }
        return new("Invalid arguments. Retry with a valid JSON object.", true);
    }

    private static async Task<ToolResult> InvokeAsync(
        ToolCall call,
        Func<ToolCall, CancellationToken, Task<ToolResult>> executeTool,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return new("Cancelled before execution.", true);
        try
        {
            return await executeTool(call, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new("Tool interrupted. Its effects may be incomplete.", true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Exception messages can contain credentials. Only the tool's explicit result is model-facing.
            return new($"Tool failed ({ex.GetType().Name}). Check the current state before retrying.", true);
        }
    }
}
