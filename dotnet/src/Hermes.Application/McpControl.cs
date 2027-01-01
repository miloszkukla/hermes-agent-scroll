using System.Collections.Immutable;
using System.Text;
using Hermes.Core;
using Hermes.Mcp;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    internal async Task<McpManager> OpenMcpManagerAsync(string? sessionId, string? workspace, Func<bool> current,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!current()) throw StaleMcp();
        var context = SynchronizationContext.Current;
        var manager = await Task.Run(() =>
        {
            FileStream? claim = null;
            McpPolicyFile? file = null;
            CancellationTokenSource? lifetime = null;
            try
            {
                lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _localLifetime.Token);
                lifetime.CancelAfter(TimeSpan.FromMinutes(15));
                var ct = lifetime.Token;
                ct.ThrowIfCancellationRequested();
                Pause.EnsureRunning();
                (LiveBoundary Boundary, long Revision)? chat = null;
                if (sessionId != null)
                {
                    claim = Claim(Profile.Home, sessionId);
                    chat = Store.ReviewModel(sessionId);
                    if (chat.Value.Boundary is { Queued: true } or { Automatic: true } ||
                        chat.Value.Boundary.Workspace != workspace ||
                        chat.Value.Boundary.Route?.Origin is { } origin &&
                        (origin == SessionStore.CodexOrigin || origin.StartsWith("Local GGUF · ", StringComparison.Ordinal)))
                        throw StaleMcp();
                }

                file = McpPolicyFile.Open(Profile, ct);
                var catalog = file.Json == null ? new McpOverview(false, []) : McpPickerPolicy.Inspect(file.Json);
                CheckMcpText(Profile.Name);
                foreach (var server in catalog.Servers) CheckMcpText(server.Name);
                catalog = catalog with { Servers = catalog.Servers.ToImmutableList() };
                lock (_settingsLock)
                {
                    var policy = new ToolPolicy(_settings, _persisted, file.Settings);
                    if (policy.Stale || policy.TemporaryGroups) throw StaleMcp();
                    var result = new ProfileMcpManager(this, file, claim, chat, policy, _temporaryKey,
                        catalog, lifetime, context, current);
                    result.Check(ct);
                    file.Verify();
                    result.Activate();
                    return result;
                }
            }
            catch (Exception ex)
            {
                lifetime?.Dispose();
                file?.Dispose();
                claim?.Dispose();
                if (ex is OperationCanceledException or DispatchPausedException) throw;
                throw new InvalidOperationException("Cannot open MCP controls. Use an idle private chat with Ask access. " +
                    "Check the profile's mcp.json and reopen the profile if its settings have changed.");
            }
        }, token);
        try
        {
            manager.Check(token);
            if (!current()) throw StaleMcp();
            return manager;
        }
        catch
        {
            manager.Dispose();
            throw;
        }
    }

    private static InvalidOperationException StaleMcp() =>
        new("The MCP review is no longer current. Reopen /mcp manage in the same idle private chat.");

    private void CheckMcpText(string value)
    {
        if (value.Length > 32768 || Encoding.UTF8.GetByteCount(value) > 32768 || value.Count(c => c == '\n') >= 256 ||
            value.Any(c => char.IsControl(c) && c != '\n') || WorkspaceReferences.HasHiddenControls(value) ||
            RedactCredentials(value) != value)
            throw new InvalidOperationException("The selected MCP settings cannot be displayed safely.");
    }

    private sealed partial class ProfileMcpManager(AgentHost host, McpPolicyFile file, FileStream? claim,
        (LiveBoundary Boundary, long Revision)? chat, ToolPolicy policy, string? key, McpOverview inventory,
        CancellationTokenSource lifetime, SynchronizationContext? context, Func<bool> current) : McpManager
    {
        private const int Ready = 0, Busy = 1, Probed = 2, Closed = 3;
        private readonly CancellationToken _lifetime = lifetime.Token;
        private int _phase;
        private McpServerInfo? _queried;
        private McpToolList? _results;

        internal override McpOverview Inventory => inventory;
        internal override bool GroupEnabled => policy.Active.Allows(Toolset.Mcp);
        internal override string ProfileName => host.Profile.Name;

        internal void Activate() => _lifetime.Register(Close);

        internal void Check(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _lifetime.ThrowIfCancellationRequested();
            host.Pause.EnsureRunning();
            lock (host._settingsLock)
            {
                if (!ReferenceEquals(host._settings, policy.Active) || !ReferenceEquals(host._persisted, policy.Baseline) ||
                    key != host._temporaryKey || policy.Active.Access != AccessMode.Ask || policy.Saved.Access != AccessMode.Ask ||
                    host._apiPin != null || host._runningAutomations != 0 || host._localChat != null ||
                    host._launchingLocal || host._codexChat != null) throw StaleMcp();
                // Side work acquires its own gate before the settings lock.
                // Never wait on either gate in the reverse order.
                if (!host._jobGate.TryEnter()) throw StaleMcp();
                try { if (host._sideJobs.Count != 0) throw StaleMcp(); }
                finally { host._jobGate.Exit(); }
                if (!host._sideGate.TryEnter()) throw StaleMcp();
                try { if (host._sideSessions.Count != 0) throw StaleMcp(); }
                finally { host._sideGate.Exit(); }
                if (chat is { } held && (host.Store.ReviewModel(held.Boundary.SessionId) != held ||
                    host.Store.HasActivePrivateJob(held.Boundary.SessionId))) throw StaleMcp();
            }
        }

        private void CheckServer(McpServerInfo server, CancellationToken token)
        {
            Check(token);
            file.Verify();
            if (!GroupEnabled || !Inventory.Enabled || !Inventory.Servers.Any(item => ReferenceEquals(server, item)))
                throw StaleMcp();
            host.CheckMcpText(server.Name);
        }

        // Post only the UI callback. Never hold the settings lock while waiting for the owner.
        private async Task<bool> OnOwnerAsync(ApprovalRequest? request, ApprovalHandler? approval, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (context == null || SynchronizationContext.Current == context) return await Ask();
            TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            context.Post(async _ =>
            {
                try { result.TrySetResult(await Ask()); }
                catch (Exception ex) { result.TrySetException(ex); }
            }, null);
            return await result.Task.WaitAsync(token).ConfigureAwait(false);

            async Task<bool> Ask()
            {
                token.ThrowIfCancellationRequested();
                if (!current()) throw StaleMcp();
                if (request == null) return true;
                var accepted = await approval!(request, token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (!current()) throw StaleMcp();
                return accepted;
            }
        }

        private void Close()
        {
            if (Interlocked.Exchange(ref _phase, Closed) is Ready or Probed) Release();
        }

        private void Finish(bool keep = false)
        {
            if (keep && Interlocked.CompareExchange(ref _phase, Probed, Busy) == Busy) return;
            Interlocked.Exchange(ref _phase, Closed);
            Release();
        }

        private void Release()
        {
            file.Dispose();
            claim?.Dispose();
            lifetime.Dispose();
        }

        public override void Dispose()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }
}
