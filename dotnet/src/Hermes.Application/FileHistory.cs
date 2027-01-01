using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private WorkspaceTools? HistoryTools(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state) || state.Mode != AccessMode.Ask ||
            Settings.Access != AccessMode.Ask || !Settings.Allows(Toolset.Files)) return null;
        var chat = Store.Get(sessionId);
        return chat is { Archived: false, Workspace: not null } && chat.Workspace == state.Workspace ? state.Tools : null;
    }

    public IReadOnlyList<WorkspaceFileChange> FileHistory(string sessionId, string? path = null) =>
        HistoryTools(sessionId)?.FileHistory(path) ?? [];

    public async Task<WorkspaceFileVersion> InspectFileAsync(string sessionId, string checkpointId,
        string path, CancellationToken token = default)
    {
        using var lease = Claim(sessionId);
        var tools = HistoryTools(sessionId) ?? throw new InvalidOperationException("The selected version is unavailable.");
        return await tools.InspectFileAsync(checkpointId, path, token).ConfigureAwait(false);
    }

    public async Task<ToolResult> SaveVersionAsync(string sessionId, string checkpointId, string path,
        string destination, ApprovalHandler approve, CancellationToken token = default)
    {
        using var lease = Claim(sessionId);
        var tools = HistoryTools(sessionId);
        if (tools == null) return new("The selected version is unavailable.", true);
        return await tools.SaveVersionAsync(checkpointId, path, destination, async (request, ct) =>
        {
            bool allowed = await approve(request, ct).ConfigureAwait(false);
            return allowed && HistoryTools(sessionId) == tools;
        }, token).ConfigureAwait(false);
    }
}
