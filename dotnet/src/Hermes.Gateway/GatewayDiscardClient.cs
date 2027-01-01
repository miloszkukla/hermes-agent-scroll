using System.Text.Json;
using static Hermes.Gateway.GatewayDiscardWire;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    readonly object _discardViewer = new();

    // An authority event can arrive while a different event is still being rendered.
    void ObserveDiscardFence(JsonElement frame)
    {
        if (frame.String("session_id") is not { } id || !_sessions.TryGetValue(id, out var state) ||
            frame.String("replay_epoch") == state.Epoch && frame.Long("seq") <= state.Sequence) return;
        Interlocked.Exchange(ref state.DiscardMount, new object());
    }

    void CheckDiscard(GatewayConnection connection, SessionState state, DiscardMount mount)
    {
        CheckQueue(connection, state);
        CheckRewindOwner(connection, state, mount.Owner);
        if (connection.MountIdentity != mount.Connection || state.Queue.Mount != mount.Mount ||
            Volatile.Read(ref state.DiscardMount) != mount.Version || Volatile.Read(ref state.RewindMount) != mount.WriteFence ||
            Volatile.Read(ref state.ChangingMount) || Volatile.Read(ref _selecting) ||
            Volatile.Read(ref state.BackgroundMount) == null || _rewinds.ContainsKey(state.Id) || _edits.ContainsKey(state.Id))
            throw Stale();
    }

    async Task<GatewayDiscardSnapshot> PollDiscardAsync(GatewayConnection connection, SessionState state,
        DiscardMount mount, CancellationToken token)
    {
        void Check() => CheckDiscard(connection, state, mount);
        Check();
        // On main a poll reuses the actor's current subscription. Never install a replacement
        // transcript, skip replay events or infer the set from a previously rendered queue.
        var data = connection.NativeDiscard
            ? await connection.RequestAsync("prompt.queue_snapshot", new { session_id = state.Id }, token, Check)
                .ConfigureAwait(false)
            : await connection.RequestAsync("session.resume", new { session_id = state.Id, omit_messages = true },
                token, Check, snapshotPoll: true).ConfigureAwait(false);
        var snapshot = Snapshot(mount, data, connection.NativeDiscard);
        token.ThrowIfCancellationRequested();
        Check();
        if (snapshot.ExecutionGeneration < Volatile.Read(ref state.Generation) ||
            snapshot.ExecutionGeneration < Volatile.Read(ref state.IncomingGeneration) ||
            snapshot.Revision < Volatile.Read(ref state.Revision) || snapshot.Sequence < Volatile.Read(ref state.Sequence))
            throw Stale();
        if (!connection.NativeDiscard)
        {
            state.Queue.Refresh(snapshot);
            state.QueueState(snapshot.Sequence!.Value, snapshot.QueueHeld);
        }
        return snapshot;
    }

    /// <summary>Read the mounted owner's complete pending rows without resolving or replaying anything.</summary>
    public async Task<GatewayDiscardSnapshot> ReadDiscardAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(sessionId);
        if (!connection.NativeDiscard && !connection.LegacyDiscard)
            throw new NotSupportedException("This gateway cannot verify a discard review.");
        await _projection.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!VisibleId(sessionId) || state.Owner.StoredId != sessionId || state.Owner.AuthorityEpoch is not > 0 ||
                state.Source is not ("cli" or "gui" or "tui" or "oneshot" or "api") ||
                string.IsNullOrWhiteSpace(state.Subscription) || string.IsNullOrWhiteSpace(state.Epoch))
                throw new InvalidOperationException("Open the exact operator chat on its original gateway first.");
            var version = new object();
            Interlocked.Exchange(ref state.DiscardMount, version);
            var mount = new DiscardMount(state.Owner, _discardViewer, connection.MountIdentity, state.Queue.Mount, version,
                Volatile.Read(ref state.RewindMount), state.Subscription, state.Epoch, state.Source);
            return await PollDiscardAsync(connection, state, mount, cancellationToken).ConfigureAwait(false);
        }
        finally { _projection.Release(); }
    }

    /// <summary>Reconcile a group member after a lost reply. This never repeats the resolution.</summary>
    public async Task<GatewayReceipt> ReadDiscardReceiptAsync(GatewayDiscardReview review, string admissionId,
        CancellationToken token = default, bool sameMountOnly = false)
    {
        ArgumentNullException.ThrowIfNull(review);
        var member = review.Group.SingleOrDefault(p => p.AdmissionId == admissionId) ??
            throw new ArgumentException("Choose a member of this reviewed execution.", nameof(admissionId));
        token.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(review.SessionId);
        void Check()
        {
            // A fresh subscription to the same authority is valid for a receipt read only.
            CheckQueue(connection, state);
            CheckRewindOwner(connection, state, review.Snapshot.Mount.Owner);
            var original = review.Snapshot.Mount;
            if (original.Viewer != _discardViewer || Volatile.Read(ref state.ChangingMount) ||
                sameMountOnly && (original.Mount != state.Queue.Mount || original.Connection != state.ConnectionIdentity ||
                    original.Subscription != state.Subscription || original.ReplayEpoch != state.Epoch))
                throw Stale();
        }
        Check();
        var result = await connection.RequestAsync("prompt.receipt",
            new { session_id = review.SessionId, admission_id = admissionId }, token, Check).ConfigureAwait(false);
        Check();
        VerifyReceipt(result, review, member, allowUnknown: true);
        return ReadReceipt(result, review.SessionId, member.InputId, admissionId);
    }

    static object DiscardRequest(GatewayDiscardReview review, bool native)
    {
        if (!native)
            return new
            {
                session_id = review.SessionId, admission_id = review.AdmissionId,
                execution_generation = review.ExecutionGeneration
            };
        return new
        {
            session_id = review.SessionId, admission_id = review.AdmissionId,
            execution_generation = review.ExecutionGeneration,
            expected_unknown_admission_ids = review.Group.Select(p => p.AdmissionId).ToArray(),
            expected_admission_ids = review.Waiting.Select(p => p.AdmissionId).ToArray(),
            expected_queue_held = review.QueueHeld, expected_session_generation = review.Snapshot.ExecutionGeneration,
            expected_authority_epoch = review.Snapshot.OwnerEpoch, subscription_id = review.Snapshot.Mount.Subscription
        };
    }

    /// <summary>After an attended review, make at most one attempt against the exact lost execution.</summary>
    public async Task<GatewayReceipt> ResolveUnknownAsync(GatewayDiscardReview review,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (Interlocked.Exchange(ref review.Used, 1) != 0) throw Stale();
        cancellationToken.ThrowIfCancellationRequested();
        var connection = Connection;
        var state = Session(review.SessionId);
        var snapshot = review.Snapshot;
        var sent = false;
        await _projection.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fresh = await PollDiscardAsync(connection, state, snapshot.Mount, cancellationToken).ConfigureAwait(false);
            if (fresh.ExecutionGeneration != snapshot.ExecutionGeneration || fresh.QueueHeld != snapshot.QueueHeld ||
                fresh.Sequence != snapshot.Sequence || fresh.Revision != snapshot.Revision ||
                !JsonElement.DeepEquals(snapshot.Rows, fresh.Rows))
                throw Stale();

            var result = await connection.RequestAsync("prompt.resolve_unknown",
                DiscardRequest(review, connection.NativeDiscard), cancellationToken, () =>
                {
                    lock (state)
                    {
                        CheckDiscard(connection, state, snapshot.Mount);
                        cancellationToken.ThrowIfCancellationRequested();
                        BeforeSessionWrite(connection, state);
                        sent = true;
                    }
                }).ConfigureAwait(false);
            // Settlement itself can advance the stream, release a queue or start a new turn.
            // Verify the responding mount and the original claim, not the next generation.
            CheckRewindOwner(connection, state, snapshot.Mount.Owner);
            if (Volatile.Read(ref state.ChangingMount)) throw Stale();
            VerifyReceipt(result, review, review.Selected);
            return ReadReceipt(result, review.SessionId, review.Selected.InputId, review.AdmissionId);
        }
        catch (GatewayRpcException problem) when (problem.Refusal is "invalid_params" or "permission_denied" or
            "not_found" or "not_attached" or "stale_generation" or "stale_epoch" or "unknown_execution" or
            "generation_conflict" or "queue_changed" or "session_busy" or "session_archived")
        {
            throw;
        }
        catch (Exception) when (sent)
        {
            throw new GatewayDiscardUncertainException(review);
        }
        finally { _projection.Release(); }
    }
}
