using Hermes.A2A;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;
using Hermes.Web;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    /// <summary>Inspect active context without starting MCP, contacting a model or modifying the conversation.</summary>
    public ContextBreakdown ContextBreakdown(string sessionId, CancellationToken token = default,
        AccessMode? accessOverride = null, bool workspaceOnly = false, string? expectedWorkspace = null,
        bool canUseDesktop = false, bool allowDelegation = false)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = Store.ReadContext(sessionId, workspaceOnly, expectedWorkspace, token);
        return SnapshotContext(snapshot, token, accessOverride, workspaceOnly, canUseDesktop, allowDelegation);
    }

    internal ContextBreakdown PrivateContext(string sessionId, CancellationToken token, bool canUseDesktop = false) =>
        SnapshotContext(Store.ReadContext(sessionId, false, null, token, privateReport: true, includeUsage: false),
            token, null, false, canUseDesktop, false);

    private ContextBreakdown SnapshotContext(ContextSnapshot snapshot, CancellationToken token,
        AccessMode? accessOverride, bool workspaceOnly, bool canUseDesktop, bool allowDelegation)
    {
        LocalModelSession? local;
        lock (_settingsLock) local = _localChat;
        if (!workspaceOnly && local?.SessionId == snapshot.Session.Id)
        {
            var history = snapshot.Active.Count == 0 ? [new ChatMessage("system", LocalModelSession.Prompt)] : snapshot.Active;
            return ContextEstimator.Measure(ContextCompressor.Resume(history), [], local.ContextLength, local.OutputTokens,
                snapshot.Summaries, token) with
            {
                ActiveMessages = snapshot.Active.Count, VisibleMessages = snapshot.Session.MessageCount,
                CompactedMessages = snapshot.CompactedMessages, Compressions = snapshot.Summaries.Count
            };
        }
        if (snapshot.ReportRoute?.Origin.StartsWith("Local GGUF · ", StringComparison.Ordinal) == true)
            throw new InvalidOperationException("The saved local model is no longer running.");
        if (snapshot.Session.ApiManaged && !workspaceOnly)
            return EstimateContext(snapshot.Session.Workspace, snapshot, token,
                snapshot.Session.Workspace == null ? AccessMode.Chat : AccessMode.Ask, true, false);
        return EstimateContext(snapshot.Session.Workspace, snapshot, token, accessOverride, workspaceOnly, canUseDesktop, allowDelegation);
    }

    /// <summary>Estimate an unsent chat without creating a session or loading project instructions.</summary>
    public ContextBreakdown NewContextBreakdown(string? workspace, CancellationToken token = default,
        bool canUseDesktop = false) => EstimateContext(workspace, null, token, null, false, canUseDesktop);

    private ContextBreakdown EstimateContext(string? workspace, ContextSnapshot? snapshot, CancellationToken token,
        AccessMode? accessOverride, bool workspaceOnly, bool canUseDesktop, bool allowDelegation = false)
    {
        token.ThrowIfCancellationRequested();
        Preferences settings;
        AccessMode mode;
        string[] secrets;
        lock (_settingsLock)
        {
            settings = _settings;
            mode = accessOverride ?? settings.Access;
            secrets = !workspaceOnly && mode != AccessMode.Chat && (settings.Allows(Toolset.Memory) ||
                mode == AccessMode.Ask && settings.Allows(Toolset.A2A) && File.Exists(Path.Combine(Profile.Home, "a2a.json")))
                ? KnownSecrets(settings, _temporaryKey) : [];
        }

        // Match SendAsync's initial prompt, but never open project files or persist this provisional prefix.
        var tools = DescribeForContextAsync(workspace, settings, mode, secrets, workspaceOnly, canUseDesktop, token, allowDelegation)
            .GetAwaiter().GetResult();
        var history = snapshot?.Active ?? [];
        var provisional = history.FirstOrDefault()?.Role is not ("system" or "developer");
        var prompt = PrepareConversationPrompt(snapshot, workspace, settings, mode, tools, secrets, workspaceOnly, preview: true);
        if (prompt != null)
            history = provisional ? [new ChatMessage("system", prompt.Effective), .. history] :
                [history[0] with { Content = prompt.Effective }, .. history.Skip(1)];
        var report = ContextEstimator.Measure(ContextCompressor.Resume(history), tools, settings.ContextWindow,
            settings.OutputTokens, snapshot?.Summaries, token);
        return report with
        {
            ActiveMessages = snapshot?.Active.Count ?? 0,
            VisibleMessages = snapshot?.Session.MessageCount ?? 0,
            CompactedMessages = snapshot?.CompactedMessages ?? 0,
            Compressions = snapshot?.Summaries.Count ?? 0,
            PromptEstimated = provisional || snapshot?.Prompt?.RefreshDue == true,
            DynamicToolsExcluded = !workspaceOnly && mode == AccessMode.Ask && settings.Allows(Toolset.Mcp) &&
                File.Exists(Path.Combine(Profile.Home, "mcp.json")),
            Toolsets = tools.GroupBy(tool => ToolBridge.HasTool(tool.Name) ? "Tool search" : Toolsets.Group(tool.Name).ToString())
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new ContextUsageCategory(group.Key.ToLowerInvariant().Replace(' ', '_'), group.Key,
                    ContextCompressor.EstimateTools([.. group]), "#B49AEA")).ToArray()
        };
    }

    private async Task<IReadOnlyList<ToolDefinition>> DescribeForContextAsync(string? workspace, Preferences settings,
        AccessMode mode, string[] secrets, bool workspaceOnly, bool canUseDesktop, CancellationToken token, bool allowDelegation = false)
    {
        token.ThrowIfCancellationRequested();
        if (mode == AccessMode.Chat) return [];
        ApprovalHandler? deny = mode == AccessMode.Ask ? (_, _) => Task.FromResult(false) : null;
        using var local = new WorkspaceTools(Profile.Home, workspace, deny, settings.Vision,
            docker: workspaceOnly ? null : settings.Docker, ssh: workspaceOnly ? null : settings.Ssh);
        using var web = await WebTools.OpenAsync(Profile.Home,
            !workspaceOnly && settings.Allows(Toolset.Web) ? deny : null, token, secrets).ConfigureAwait(false);
        using var peers = A2aTools.Open(Profile.Home, "preview",
            !workspaceOnly && settings.Allows(Toolset.A2A) ? deny : null, secrets);
        return TurnTools.Describe(settings, local, web, peers, [], mode, workspaceOnly,
            canAsk: true, canApprove: deny != null, canUseDesktop: canUseDesktop, allowDelegation: allowDelegation).Definitions;
    }
}
