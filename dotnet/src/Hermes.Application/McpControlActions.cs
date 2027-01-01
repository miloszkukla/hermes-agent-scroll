using System.Collections.Immutable;
using Hermes.Core;
using Hermes.Mcp;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private sealed partial class ProfileMcpManager
    {
        private string Header(McpServerInfo server) => $"Profile   {ProfileName}\nServer   {server.Name}\n";

        internal override Task<McpToolList?> ProbeAsync(McpServerInfo server, ApprovalHandler approval, CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref _phase, Busy, Ready) != Ready) throw StaleMcp();
            return Task.Run(async () =>
            {
                bool keep = false;
                try
                {
                    using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, token);
                    var ct = operation.Token;
                    if (!server.Enabled) throw StaleMcp();
                    int reviews = 0;
                    bool allowed = false;
                    ApprovalRequest? consent = null;
                    void Current()
                    {
                        OnOwnerAsync(null, null, ct).GetAwaiter().GetResult();
                        CheckServer(server, ct);
                        if (consent != null) host.CheckMcpText(consent.Details);
                    }
                    async Task<bool> Review(ApprovalRequest startup, CancellationToken pending)
                    {
                        if (Interlocked.Increment(ref reviews) != 1 || startup.ToolName != "mcp_connect")
                            throw StaleMcp();
                        var details = Header(server) + "\n" + startup.Description + "\n" + startup.Details +
                            "\n\nInspect this server once and close it. No tool call or policy change.";
                        consent = new("mcp_connect", "Connect once to inspect the available MCP tools?",
                            details.Replace("\r\n", "\n", StringComparison.Ordinal));
                        CheckServer(server, ct);
                        host.CheckMcpText(consent.Details);
                        allowed = await OnOwnerAsync(consent, approval, pending).ConfigureAwait(false);
                        Current();
                        return allowed;
                    }

                    Current();
                    var result = await McpSession.ProbeToolsAsync(file.Json!, server.Name, Review,
                        host.RedactCredentials, Current, ct).ConfigureAwait(false);
                    Current();
                    if (result == null) return null;
                    if (!allowed || reviews != 1 || result.Unavailable is < 0 or > 96 ||
                        result.Tools.Count > 96 || result.Tools.DistinctBy(t => t.Name, StringComparer.Ordinal).Count() != result.Tools.Count)
                        throw StaleMcp();
                    foreach (var item in result.Tools)
                    {
                        host.CheckMcpText(item.Name);
                        if (item.Requires != null && !result.Tools.Any(t => t.Name == item.Requires)) throw StaleMcp();
                    }
                    _queried = server;
                    _results = result with { Tools = result.Tools.ToImmutableList() };
                    keep = true;
                    return _results;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not DispatchPausedException)
                {
                    throw new InvalidOperationException("Could not inspect this MCP server. Check its configuration and " +
                        "permissions. Reopen /mcp manage to retry. No tool was called.");
                }
                finally { Finish(keep); }
            });
        }

        internal override Task<bool> SetEnabledAsync(McpServerInfo server, bool enabled, ApprovalHandler approval, CancellationToken token) =>
            SaveAsync(server, Ready, () =>
            {
                if (server.Enabled == enabled) throw StaleMcp();
                var json = McpPickerPolicy.SetEnabled(file.Json!, server.Name, enabled);
                string transport = server.Local ? "Local command" : "HTTP endpoint";
                string effect = enabled
                    ? "Off → On. Future eligible turns may ask to connect. Each tool call needs approval."
                    : "On → Off. Future turns skip this server.";
                return (json, $"{transport}\n{effect}\n\nThis change will not contact the server.");
            }, approval, token);

        internal override Task<bool> SelectToolsAsync(McpServerInfo server, McpToolList probe, IReadOnlyList<string> selected,
            ApprovalHandler approval, CancellationToken token)
        {
            if (selected.Count > 96) throw StaleMcp();
            var copy = selected.ToArray();
            return SaveAsync(server, Probed, () =>
            {
                if (!ReferenceEquals(server, _queried) || !ReferenceEquals(probe, _results) || probe.Tools.Count == 0)
                    throw StaleMcp();
                var names = copy.ToHashSet(StringComparer.Ordinal);
                if (names.Count != copy.Length || !names.IsSubsetOf(probe.Tools.Select(t => t.Name)) ||
                    probe.Tools.Any(t => names.Contains(t.Name) && t.Requires != null && !names.Contains(t.Requires)))
                    throw StaleMcp();
                var ordered = probe.Tools.Where(t => names.Contains(t.Name)).Select(t => t.Name).ToArray();
                var json = McpPickerPolicy.SelectTools(file.Json!, server.Name, ordered);
                var rows = string.Join('\n', probe.Tools.Select(t => $"{State(t.Selected)} -> {State(names.Contains(t.Name))}   {t.Name}"));
                string missing = probe.Unavailable == 0 ? "" : $"\nRemove {probe.Unavailable} earlier selections no longer listed.";
                return (json, $"Keep only {names.Count} of {probe.Tools.Count} listed tools.\n\nBefore -> After\n{rows}\n{missing}\n" +
                    "Unlisted and newly advertised tools stay off. Existing filters and opt-ins still apply.");
                static string State(bool on) => on ? "On " : "Off";
            }, approval, token);
        }

        private Task<bool> SaveAsync(McpServerInfo server, int required, Func<(string Json, string Details)> prepare,
            ApprovalHandler approval, CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref _phase, Busy, required) != required) throw StaleMcp();
            return Task.Run(async () =>
            {
                try
                {
                    using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, token);
                    var ct = operation.Token;
                    CheckServer(server, ct);
                    var (json, changes) = prepare();
                    if (json == file.Json) return false;
                    var request = new ApprovalRequest("mcp_policy", "Save these MCP permissions for this profile?",
                        Header(server) + "\n" + changes + "\n\nUpdate mcp.json for future turns. Running turns keep their existing tools.");
                    void Verify()
                    {
                        Check(ct);
                        host.CheckMcpText(request.Details);
                    }
                    Verify();
                    if (!await OnOwnerAsync(request, approval, ct).ConfigureAwait(false)) return false;
                    CheckServer(server, ct);
                    await OnOwnerAsync(null, null, ct).ConfigureAwait(false);
                    lock (host._settingsLock)
                    {
                        Verify();
                        file.Save(json, Verify, ct);
                    }
                    return true;
                }
                catch (McpPolicyFile.RecoveryNeeded) { throw; }
                catch (Exception ex) when (ex is not OperationCanceledException and not DispatchPausedException)
                {
                    throw new InvalidOperationException("Could not confirm the MCP update. Check the current profile " +
                        "and reopen /mcp manage before retrying.");
                }
                finally { Finish(); }
            });
        }
    }
}
