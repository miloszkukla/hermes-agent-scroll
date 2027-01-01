using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

public sealed record MixtureResult(string SessionId, string? Answer, string Notice, bool Committed)
{
    public override string ToString() => Notice;
}

public delegate Task<bool> MixtureApprovalHandler(ApprovalRequest request, IReadOnlyList<string> advisorReplies,
    CancellationToken token);

public sealed partial class AgentHost
{
    private readonly Lock _mixtureGate = new();
    private MixtureRun? _activeMixture;
    private bool _mixturesClosed;
    private bool _disposeAfterMixture;
    internal TimeSpan MixturePhaseTimeout { get; init; } = TimeSpan.FromSeconds(90);

    private sealed class MixtureRun(CancellationToken caller)
    {
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(caller);
        // Keep slow provider cancellation callbacks off the caller's cancellation path.
        internal readonly CancellationTokenSource Dispatch = new();
        internal Task Pending = Task.CompletedTask;
        internal FileStream? Claim;
        internal MixtureLease? Lease;
    }

    /// <summary>One private, explicitly approved turn. A first decline creates no chat or receipt.</summary>
    public Task<MixtureResult?> RunMixtureAsync(string? sessionId, string? workspace, string? model,
        string prompt, MixturePreset preset, ApprovalHandler approve, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approve);
        return RunReviewedMixtureAsync(sessionId, workspace, model, prompt, preset,
            (request, _, ct) => approve(request, ct), token);
    }

    /// <summary>Also exposes the exact safe advisor text separately for accessible, plain-text review.</summary>
    public async Task<MixtureResult?> RunReviewedMixtureAsync(string? sessionId, string? workspace, string? model,
        string prompt, MixturePreset preset, MixtureApprovalHandler approve, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(approve);
        token.ThrowIfCancellationRequested();
        MixtureRun run;
        lock (_mixtureGate)
        {
            ObjectDisposedException.ThrowIf(_mixturesClosed, this);
            if (_activeMixture != null)
                throw new InvalidOperationException("A mixture request is still in progress. Wait for it to finish.");
            _activeMixture = run = new(token);
        }
        try
        {
            run.Stop.CancelAfter(TimeSpan.FromMinutes(10));
            var lifetime = run.Stop.Token;
            var plan = PrepareMixture(sessionId, workspace, model, prompt, preset, lifetime);
            var advisors = new MixtureBatch(prompt, plan.AdvisorCount, plan.Settings.ContextWindow,
                plan.Options[0].MaxOutputTokens);
            var first = ReviewMixture(plan, advisors, null, lifetime);
            if (!await ConfirmMixtureAsync(run, approve, first, []).ConfigureAwait(false)) return null;

            // Reserve the same chat ID even when its first row has yet to be created.
            run.Claim = Claim(plan.Snapshot.SessionId);
            lock (_settingsLock)
            {
                if (first != ReviewMixture(plan, advisors, null, lifetime)) throw MixtureChanged();
                run.Lease = Store.StartMixture(plan.Snapshot, lifetime);
            }
            var replies = await QueryMixtureAsync(run, plan, advisors, first).ConfigureAwait(false);
            var aggregate = new MixtureBatch(prompt, plan.AdvisorCount, plan.Settings.ContextWindow,
                plan.Options[^1].MaxOutputTokens, replies);
            var second = ReviewMixture(plan, aggregate, run.Lease, lifetime);
            if (!await ConfirmMixtureAsync(run, approve, second, Array.AsReadOnly(replies)).ConfigureAwait(false))
                return EndMixture(run.Lease, MixtureStatus.Declined, "Aggregator declined. Its request was not sent.");

            var answer = (await QueryMixtureAsync(run, plan, aggregate, second).ConfigureAwait(false))[0];
            lock (_settingsLock)
            {
                if (second != ReviewMixture(plan, aggregate, run.Lease, lifetime, publishing: true)) throw MixtureChanged();
                if (!Store.FinishMixture(run.Lease, MixtureStatus.Completed, answer, lifetime)) throw MixtureChanged();
            }
            return new(run.Lease.SessionId, answer, "Mixture answer saved. The normal chat model is unchanged.", true);
        }
        catch (Exception ex) when (run.Lease != null && ex is not OutOfMemoryException)
        {
            bool cancelled = run.Stop.IsCancellationRequested;
            string reason = cancelled ? "Mixture cancelled." : ex switch
            {
                TimeoutException => "A mixture request timed out.",
                DispatchPausedException => "Mixture stopped because dispatch is paused.",
                InvalidOperationException => "The approved mixture or its conversation is no longer available.",
                _ => "The mixture did not produce a complete, safe answer."
            };
            return EndMixture(run.Lease, cancelled ? MixtureStatus.Cancelled : MixtureStatus.Failed, reason);
        }
        finally
        {
            // Cancellation returns promptly. A still-running provider owns the capacity,
            // database and exclusive conversation claim until its final usage report.
            _ = ReleaseMixtureAsync(run);
        }
    }

    private static async Task<bool> ConfirmMixtureAsync(MixtureRun run, MixtureApprovalHandler approve,
        ApprovalRequest review, IReadOnlyList<string> replies)
    {
        run.Stop.Token.ThrowIfCancellationRequested();
        var decision = approve(review, replies, run.Dispatch.Token);
        run.Pending = decision;
        bool accepted = await decision.WaitAsync(run.Stop.Token).ConfigureAwait(false);
        run.Stop.Token.ThrowIfCancellationRequested();
        return accepted;
    }

    private MixtureResult EndMixture(MixtureLease lease, MixtureStatus status, string reason)
    {
        bool settled;
        try { settled = Store.FinishMixture(lease, status); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { settled = false; }
        var notice = reason + " No conversation messages were saved. Requests already sent may incur charges. " +
            "Nothing will be retried automatically.";
        if (!settled) notice += " The final receipt could not be verified.";
        return new(lease.SessionId, null, notice, false);
    }

    private async Task ReleaseMixtureAsync(MixtureRun run)
    {
        try
        {
            if (!run.Pending.IsCompleted || run.Stop.IsCancellationRequested)
                await CancelAsync(run.Dispatch).ConfigureAwait(false);
            await run.Pending.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { } // The caller already has the outcome.
        finally
        {
            run.Claim?.Dispose();
            run.Dispatch.Dispose();
            bool close;
            lock (_mixtureGate)
            {
                _activeMixture = null;
                close = _disposeAfterMixture;
            }
            run.Stop.Dispose();
            if (close) CloseAfterGoalReview();
        }
    }

    private void CloseMixtures()
    {
        lock (_mixtureGate)
        {
            _mixturesClosed = true;
            if (_activeMixture is { } run) _ = CancelAsync(run.Stop);
        }
    }

    private void DisposeStoreAfterMixtures()
    {
        lock (_mixtureGate)
        {
            if (_activeMixture != null)
            {
                _disposeAfterMixture = true;
                return;
            }
        }
        CloseAfterGoalReview();
    }

    private void DisposeMixtureStore()
    {
        try { Store.Dispose(); }
        finally { Retention.Close(); }
    }
}
