using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

/// <summary>One read-only execution with an ephemeral transcript. No access to parent tools or replay.</summary>
internal static class SideJobExecution
{
    internal static async Task<(SideJobStatus Status, string? Text)> RunAsync(Profile profile, SideJobPlan plan,
        IChatProvider provider, Action<TokenUsage> charge, CancellationToken token, Action checkOwner)
    {
        if (provider is FallbackChatProvider) throw new InvalidOperationException("Side jobs cannot switch providers.");
        // Preserve the runtime's private replay channel for native HTTP providers, which already meter once.
        if (provider is not HttpChatProvider) provider = new MeteredProvider(provider);
        using var reader = plan.Workspace == null ? null : new WorkspaceTools(profile.Home, plan.Workspace, checkpoints: false);
        var budget = plan.Window - plan.Options.MaxOutputTokens - ContextCompressor.EstimateTools(plan.Tools) - 128;
        var hidden = new HashSet<string>(plan.OmitFromSummary, StringComparer.Ordinal);
        int reads = 0;
        bool incomplete = false;
        try
        {
            var reply = await new AgentLoop(provider).RunAsync(plan.Input, plan.Tools, ExecuteAsync,
                Observe, _ => { }, Select, charge, plan.Iterations, token, onWrapUp: () => incomplete = true).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (incomplete) return (SideJobStatus.Incomplete, null);
            var result = SideJobPlan.Answer(reply, hidden);
            if (plan.Session.ApiManaged)
                result = WorkerSummary.Clean(result, plan.OmitFromSummary, privateFinding: true);
            return result == null ? (SideJobStatus.Failed, null) : (SideJobStatus.Completed, result);
        }
        catch (InvalidDataException) when (incomplete)
        {
            return (SideJobStatus.Incomplete, null);
        }

        Task<IReadOnlyList<ChatMessage>> Select(IReadOnlyList<ChatMessage> rows, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            checkOwner();
            plan.Recheck(profile);
            if (ContextCompressor.EstimateTokens(rows) > budget)
            {
                incomplete = true;
                throw new InvalidDataException();
            }
            return Task.FromResult(rows);
        }

        Task Observe(ChatMessage row)
        {
            token.ThrowIfCancellationRequested();
            if (row.Role == "assistant" && row.ToolCalls is { Count: > 0 } batch)
            {
                if (row.IsError || row.Attachments is { Count: > 0 } ||
                    batch.Any(call => !plan.Tools.Any(tool => tool.Name == call.Name)))
                    throw new InvalidDataException();
                reads += batch.Count;
                if (reads > 16)
                {
                    incomplete = true;
                    throw new InvalidDataException();
                }
                foreach (var call in batch)
                    if (call.Arguments.Length is > 0 and <= 16_384)
                        hidden.Add(call.Arguments);
            }
            else if (row.Role != "tool") return Task.CompletedTask;
            if (row.Content.Length is > 0 and <= 16_384)
                hidden.Add(row.Content);
            return Task.CompletedTask;
        }

        async Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (reader == null || call.Name is not ("read_file" or "search_files"))
                return new("This job cannot use that tool.", true);
            checkOwner();
            plan.Recheck(profile);
            var result = await DelegatedTasks.ExecuteAsync(reader, plan.Tools, call, ct, plan.Secrets).ConfigureAwait(false);
            checkOwner();
            plan.Recheck(profile);
            return result.Content.Length > 65_536 ? new("Request a smaller read or a narrower search.", true) : result;
        }
    }

    private sealed class MeteredProvider(IChatProvider inner) : IChatProvider
    {
        public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
            Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default)
        {
            int finished = 0;
            try
            {
                return await inner.CompleteAsync(messages, tools, onText, usage =>
                {
                    if (Interlocked.Exchange(ref finished, 1) == 0) onUsage?.Invoke(usage);
                }, cancellationToken).ConfigureAwait(false);
            }
            finally { Interlocked.Exchange(ref finished, 1); }
        }
    }
}
