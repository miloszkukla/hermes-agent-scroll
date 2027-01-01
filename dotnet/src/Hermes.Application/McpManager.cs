using Hermes.Core;
using Hermes.Mcp;

namespace Hermes.Application;

/// <summary>A private, single-use view of the current profile. No command, endpoint or credentials are displayed here.</summary>
internal abstract class McpManager : IDisposable
{
    internal abstract McpOverview Inventory { get; }
    internal abstract bool GroupEnabled { get; }
    internal abstract string ProfileName { get; }

    internal abstract Task<McpToolList?> ProbeAsync(McpServerInfo server, ApprovalHandler approval, CancellationToken token);
    internal abstract Task<bool> SetEnabledAsync(McpServerInfo server, bool enabled, ApprovalHandler approval, CancellationToken token);
    internal abstract Task<bool> SelectToolsAsync(McpServerInfo server, McpToolList probe, IReadOnlyList<string> selected,
        ApprovalHandler approval, CancellationToken token);

    public abstract void Dispose();
}
