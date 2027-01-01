using System.Text.Json;
using Hermes.Core;
using Hermes.Mcp;
using Hermes.Tools;

namespace Hermes.Application;

internal sealed record ToolControlReport(string Title, string Body, bool Changed = false);

public sealed partial class AgentHost
{
    private sealed record ToolPolicy(Preferences Active, Preferences Baseline, Preferences Saved)
    {
        internal bool Stale => Saved with { LastSession = Baseline.LastSession } != Baseline;
        internal bool TemporaryGroups => Active.DisabledToolsets != Baseline.DisabledToolsets;
    }

    private const string StaleTools = "Tool settings changed. Reopen this profile and review the groups again.";
    private const string Effect = "Applies to future turns in this client and future launches of this profile. " +
        "Running turns keep their existing permissions. Other open clients must reopen the profile.";
    private const string ApprovalScope = "Existing access limits, workspace boundaries and per-use approvals still apply.";

    internal async Task<ToolControlReport> ReviewToolControlsAsync(ToolControlCommand command, string? sessionId,
        string? workspace, ApprovalHandler? approve, bool canUseDesktop = false, CancellationToken token = default)
    {
        if (command.Kind == ToolControlKind.ManageMcp) throw new InvalidOperationException(ToolControlCommand.Hint);
        using var pins = new WorktreePins(token);
        var policy = await Task.Run(() =>
        {
            CheckToolSession(sessionId, workspace);
            try
            {
                pins.BindRoot(Profile.Home);
                pins.File(Profile.SettingsPath, 1024 * 1024, optional: true);
                ToolPolicy snapshot;
                lock (_settingsLock) snapshot = new(_settings, _persisted, Profile.Load());
                pins.Verify();
                return snapshot;
            }
            catch (Exception ex) when (ToolConfigError(ex)) { throw new InvalidOperationException(StaleTools); }
        }, token);

        if (!command.ChangesPolicy)
            return await Task.Run(() => InspectToolControlsAsync(command, policy, workspace, canUseDesktop, token), token);

        bool enable = command.Kind == ToolControlKind.Enable;
        var before = policy.Active.DisabledToolsets;
        var after = enable ? before & ~command.Groups : before | command.Groups;
        var next = policy.Active with { DisabledToolsets = after };
        void Check()
        {
            token.ThrowIfCancellationRequested();
            Pause.EnsureRunning();
            if (policy.Stale || policy.TemporaryGroups || !ReferenceEquals(policy.Active, _settings) ||
                !ReferenceEquals(policy.Baseline, _persisted)) throw new InvalidOperationException(StaleTools);
            if (policy.Active.Access != AccessMode.Ask || policy.Saved.Access != AccessMode.Ask)
                throw new InvalidOperationException("Saving tool groups requires Ask access in this client and profile.");
            CheckApiSettings(next, null);
            CheckToolSession(sessionId, workspace);
        }

        lock (_settingsLock) Check();
        if (before == after) return new("Tool groups", "These groups already have the requested setting. Nothing changed.");
        var updates = ToolControlCommand.Names.Where(group => ((before ^ after) & group) != 0)
            .Select(g => $"{GroupName(g)}    {State(before, g)} → {State(after, g)}\n{ToolGroupDescription(g)}");
        var details = $"Profile    {Profile.Name}\n\n{string.Join("\n\n", updates)}\n\n{Effect}\n{ApprovalScope}\n" +
            "This does not stop running processes, revoke previous disclosures or erase queued messages.";
        var request = new ApprovalRequest("change_toolsets", "Save these tool group permissions to the profile?", details);
        if (approve == null) throw new InvalidOperationException(ToolControlCommand.Hint);
        var accepted = await approve(request, token);
        token.ThrowIfCancellationRequested();
        if (!accepted) return new("Tool groups", "Tool group change declined. Nothing changed.");

        lock (_settingsLock)
        {
            Check();
            try { pins.Verify(); }
            catch (Exception ex) when (ToolConfigError(ex)) { throw new InvalidOperationException(StaleTools); }
            token.ThrowIfCancellationRequested();
            // The profile compare-and-swap also rechecks settings under the shared writer lock. Persist only
            // this flag mask. Keep temporary model, terminal, access and provider choices in this process.
            _persisted = Profile.Save(policy.Baseline with { DisabledToolsets = after }, policy.Baseline);
            // TurnTools filters each new catalog. Existing turns own their snapshots and cached executors
            // may hold active processes, approvals, undo history and pending plans. Do not dispose them.
            _settings = next;
        }
        return new("Tool groups saved", $"Saved for profile {Profile.Name}.\n{GroupRows(after, command.Groups)}\n\n{Effect}", true);
    }

    private void CheckToolSession(string? id, string? workspace)
    {
        if (id != null && (Store.Get(id) is not { ApiManaged: false, Archived: false } row ||
            row.Workspace != workspace || ChatInUse(id)))
            throw new InvalidOperationException(ToolControlCommand.Hint);
    }

    private static bool ToolConfigError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
            ArgumentException or NotSupportedException or FormatException or InvalidOperationException;

    private async Task<ToolControlReport> InspectToolControlsAsync(ToolControlCommand command, ToolPolicy policy,
        string? workspace, bool desktop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var active = policy.Active;
        var scope = $"Profile    {Profile.Name}    •    Access    {active.Access}\n";
        if (active.Access == AccessMode.Chat) scope += "Chat-only access hides all model tools.\n";
        if (active.Access == AccessMode.ReadOnly) scope += "Read-only access hides tools that require approval.\n";
        if (policy.Stale || policy.TemporaryGroups)
        {
            scope += "Saved settings differ from this client. Reopen the profile to apply them.\n";
            if (policy.Saved.DisabledToolsets != active.DisabledToolsets)
                scope += $"Disabled here    {DisabledGroups(active)}\nDisabled on disk    {DisabledGroups(policy.Saved)}\n";
        }

        if (command.Kind == ToolControlKind.Catalog)
        {
            // Keep this report offline. In particular do not resolve provider, peer, search or MCP keys.
            var local = active with { DisabledToolsets = active.DisabledToolsets | Toolset.Web | Toolset.A2A | Toolset.Mcp };
            var definitions = await DescribeForContextAsync(workspace, local, active.Access, [], false, desktop, token);
            var catalog = definitions.Count == 0 ? "No local tools available." :
                string.Join("\n\n", definitions.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => t.Name + "\n" + t.Description));
            return new("Agent tools", scope + "\n" + catalog +
                "\n\nWeb, A2A and MCP tools are evaluated separately at turn time. Use /tools list for group policy.");
        }

        if (command.Kind == ToolControlKind.Groups)
            return new("Tool groups", scope + "\n" + GroupRows(active.DisabledToolsets, command.Groups) +
                "\n\nEnabled groups still depend on access, workspace, setup and available features.\n" +
                "Use /tools enable GROUP or /tools disable GROUP to review profile changes.");

        var lines = new List<string> { scope };
        if (command.Kind is ToolControlKind.Reload or ToolControlKind.ReloadSkills)
        {
            var skills = Library.Skills.List();
            lines.Add($"Skills    {State(active.DisabledToolsets, Toolset.Skills)}    •    " +
                $"{skills.Count(s => !s.IsBundled)} local    •    {skills.Count(s => s.IsBundled)} bundled");
            lines.Add("The skill index is read again for each turn. No guide was activated.");
        }
        if (command.Kind is ToolControlKind.Mcp or ToolControlKind.Reload or ToolControlKind.ReloadMcp)
            lines.Add(InspectLocalMcp(active, token));
        if (command.Kind != ToolControlKind.Mcp)
            lines.Add("Local inspection only. No settings or environment variables were imported.");
        return new(command.Kind == ToolControlKind.Mcp ? "MCP configuration" : "Local configuration check",
            string.Join("\n\n", lines));
    }

    private string InspectLocalMcp(Preferences active, CancellationToken token)
    {
        string summary = $"MCP group    {State(active.DisabledToolsets, Toolset.Mcp)}\n";
        try
        {
            using var pins = new WorktreePins(token);
            pins.BindRoot(Profile.Home);
            var data = pins.File(Path.Combine(Profile.Home, "mcp.json"), 256 * 1024, optional: true);
            pins.Verify();
            if (data == null) summary += "No mcp.json file is configured.";
            else
            {
                var policy = McpSession.InspectConfiguration(FileAccessPolicy.Decode(data));
                summary += $"Configuration    {(policy.Enabled ? "enabled" : "disabled")}\n" +
                    $"{policy.Allowed} of {policy.Servers} server entries enabled    •    {policy.Commands} local    •    {policy.Http} HTTP\n" +
                    $"Resource opt-ins    {policy.Resources}    •    Prompt opt-ins    {policy.Prompts}";
            }
        }
        catch (Exception ex) when (ToolConfigError(ex))
        {
            summary += "Unable to verify mcp.json. Check the file type, size and configuration.";
        }
        return summary + "\nNo servers started or contacted. Discovery still requires approval on an eligible turn.";
    }

    private static string DisabledGroups(Preferences settings) => settings.DisabledToolsets == Toolset.None ? "none" :
        string.Join(", ", ToolControlCommand.Names.Where(g => !settings.Allows(g)).Select(GroupName));

    private static string GroupRows(Toolset disabled, Toolset groups) => string.Join("\n",
        ToolControlCommand.Names.Where(g => (groups & g) != 0).Select(g =>
            $"{GroupName(g),-12} {State(disabled, g),-9} {ToolGroupDescription(g)}"));

    private static string GroupName(Toolset group) => group.ToString().ToLowerInvariant();
    private static string State(Toolset disabled, Toolset group) => (disabled & group) != 0 ? "disabled" : "enabled";

    private static string ToolGroupDescription(Toolset group) => group switch
    {
        Toolset.Files => "Read, search and propose changes to project files and inspect images.",
        Toolset.Terminal => "Run approved commands, manage jobs and use optional local Python.",
        Toolset.Skills => "Include guide names in prompts, open guides and propose edits.",
        Toolset.Memory => "Include saved notes in prompts and propose updates.",
        Toolset.History => "Search saved conversations for relevant excerpts.",
        Toolset.Planning => "Read and update the conversation’s task list.",
        Toolset.Routines => "Manage scheduled prompts.",
        Toolset.Board => "Read and change the profile’s Kanban board.",
        Toolset.Delegation => "Assign tasks to additional model calls.",
        Toolset.Web => "Search and browse public pages with configured services.",
        Toolset.Mcp => "Request approved access to configured MCP servers.",
        Toolset.Clarify => "Ask follow-up questions during a turn.",
        Toolset.Images => "Generate images using the configured service.",
        Toolset.A2A => "Exchange approved messages with configured peer agents.",
        Toolset.Desktop => "Control supported desktop views and appearance after approval.",
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };
}
