using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private readonly Lock _liveGate = new();
    private readonly Dictionary<string, LiveGrant> _liveGrants = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _liveShutdown = new();

    private sealed class LiveGrant(LiveReplyShare share, LiveBoundary boundary, Preferences settings,
        ProviderOptions provider, string[] masks)
    {
        internal LiveReplyShare Share { get; } = share;
        internal LiveBoundary Boundary { get; } = boundary;
        internal Preferences Settings { get; } = settings;
        internal ProviderOptions Provider { get; } = provider;
        internal string[] Masks { get; } = masks;
        internal bool Taken { get; set; }
    }

    /// <summary>Arm one direct private send. No chat lock is held while waiting for the viewer.</summary>
    public LiveReplyShare ArmLiveReply(string sessionId)
    {
        Pause.EnsureRunning();
        using var lease = Claim(sessionId, arming: true);
        var boundary = Store.ReadLiveBoundary(sessionId);
        if (boundary.Queued || boundary.Automatic)
            throw new InvalidOperationException("Finish queued or automatic work before sharing a direct reply.");
        lock (_settingsLock)
        {
            var provider = LiveProvider(boundary);
            var masks = BundleSecrets();
            lock (_liveGate)
            {
                _liveShutdown.Token.ThrowIfCancellationRequested();
                if (_liveGrants.TryGetValue(sessionId, out var current) && !current.Share.Closed)
                    throw new InvalidOperationException("Stop the existing live invitation before sharing again.");
                var share = new LiveReplyShare(sessionId, LivePipe.Create(Profile, Store, sessionId));
                _liveGrants[sessionId] = new(share, boundary, _settings, provider, masks);
                _ = ForgetClosedShareAsync(share);
                return share;
            }
        }
    }

    private async Task ForgetClosedShareAsync(LiveReplyShare share)
    {
        await share.Pipe.Completion.ConfigureAwait(false);
        lock (_liveGate)
        {
            if (_liveGrants.TryGetValue(share.SessionId, out var grant) && grant.Share == share)
                _liveGrants.Remove(share.SessionId);
        }
    }

    /// <summary>Watch one invitation without acquiring the writer lease or editing chat state.</summary>
    public async Task ObserveLiveReplyAsync(string sessionId, string invitation, Action<LiveReplyFrame> receive,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(receive);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _liveShutdown.Token);
        await LivePipe.ObserveAsync(Profile, Store, sessionId, invitation, frame =>
        {
            lifetime.Token.ThrowIfCancellationRequested();
            receive(new(frame.Revision, frame.BaseSequence, frame.Text));
        }, lifetime.Token).ConfigureAwait(false);
    }

    // Only the explicit handle on a public, attended SendAsync can take a grant. Looking up
    // an armed session by ID must never implicitly opt another turn into publication.
    private LiveGrant TakeLiveReply(LiveReplyShare share)
    {
        lock (_liveGate)
        {
            if (!_liveGrants.TryGetValue(share.SessionId, out var grant) || grant.Share != share ||
                grant.Taken || share.Closed || _liveShutdown.IsCancellationRequested ||
                !share.Connected && DateTimeOffset.UtcNow >= share.ExpiresAt)
                throw new InvalidOperationException("This live invitation expired, closed or was already used. " +
                    "Review the message and start a new share or send privately.");
            grant.Taken = true;
            return grant;
        }
    }

    private void DisarmLiveReply(string id)
    {
        lock (_liveGate)
        {
            if (_liveGrants.TryGetValue(id, out var grant) && !grant.Taken) grant.Share.Dispose();
        }
    }

    private void CloseLiveReplies()
    {
        lock (_liveGate)
        {
            _ = _liveShutdown.CancelAsync();
            foreach (var grant in _liveGrants.Values) grant.Share.Dispose();
            _liveGrants.Clear();
        }
    }

    private static InvalidOperationException LiveChanged() => new(
        "The private chat, model or settings changed. Review the message and start a new share or send privately.");

    // A managed local server has its own one-off destination. Never route a stale local
    // conversation through the default provider. Do not bind a legacy chat as a side effect.
    private ProviderOptions LiveProvider(LiveBoundary boundary)
    {
        if (_apiPin != null || _localChat?.SessionId == boundary.SessionId || boundary.Route != RouteFor(_settings) ||
            Profile.Load() with { LastSession = _persisted.LastSession } != _persisted)
            throw LiveChanged();
        var model = string.IsNullOrWhiteSpace(boundary.Model) ? _settings.Model : boundary.Model;
        if (string.IsNullOrWhiteSpace(model)) throw LiveChanged();
        return _settings.Provider(_temporaryKey, model);
    }

    private void CheckLiveReply(LiveGrant grant, ProviderOptions? actual = null)
    {
        lock (_settingsLock)
        {
            if (grant.Settings != _settings with { LastSession = grant.Settings.LastSession } ||
                actual != null && actual != grant.Provider || LiveProvider(grant.Boundary) != grant.Provider ||
                !BundleSecrets().SequenceEqual(grant.Masks) ||
                Store.ReadLiveBoundary(grant.Share.SessionId) != grant.Boundary)
                throw LiveChanged();
        }
    }

    private static void RequireLiveTurn(LiveGrant grant, string sessionId, string text, TurnCallbacks callbacks,
        IReadOnlyList<ChatAttachment>? attachments, bool unattended, AccessMode? accessOverride, bool workspaceOnly,
        string? modelOverride, string? expectedWorkspace, QueueClaim? queued)
    {
        if (sessionId != grant.Share.SessionId || modelOverride != null && modelOverride != grant.Provider.Model)
            throw LiveChanged();
        if (unattended || workspaceOnly || queued != null || expectedWorkspace != null || accessOverride != null ||
            callbacks.MessagingStyle || callbacks.AllowDelegation || callbacks.WorkerScope != null ||
            callbacks.Approve == null || callbacks.WorkspaceInput != null || attachments is { Count: > 0 } ||
            AttachedContext.IsExpanded(text) || WorkspaceReferences.HasReferences(text))
            throw new InvalidOperationException("Live viewing requires a direct, attended private text message. " +
                "Remove attachments and file or skill expansions before sharing.");
    }
}
