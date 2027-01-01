using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private sealed partial class GoalReview
    {
        private async Task<GoalContract> AskAsync(string objective, int budget, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(host.GoalDraftTimeout);
            var deadline = timeout.Token;
            var dispatch = _dispatch.Token;
            var call = Task.Run(() => SubmitAsync(objective, budget, deadline, dispatch), deadline);
            _call = call;
            try
            {
                var proposed = await call.WaitAsync(deadline);
                deadline.ThrowIfCancellationRequested();
                return proposed;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException();
            }
        }

        private async Task<GoalContract> SubmitAsync(string objective, int budget, CancellationToken deadline,
            CancellationToken dispatch)
        {
            int admission = 0;
            GoalDraftReceipt? receipt = null;
            async Task BeforeRequestAsync(CancellationToken ct)
            {
                if (Interlocked.Exchange(ref admission, 1) != 0) throw ContractChanged();
                deadline.ThrowIfCancellationRequested();
                ct.ThrowIfCancellationRequested();
                if (_context == null || SynchronizationContext.Current == _context)
                {
                    if (!current()) throw ContractChanged();
                }
                else
                {
                    var here = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _context.Post(_ =>
                    {
                        try { here.TrySetResult(!deadline.IsCancellationRequested && current()); }
                        catch (Exception ex) { here.TrySetException(ex); }
                    }, null);
                    if (!await here.Task.WaitAsync(deadline).ConfigureAwait(false)) throw ContractChanged();
                }
                lock (host._settingsLock)
                {
                    Check(deadline);
                    ct.ThrowIfCancellationRequested();
                    receipt = host.Store.BeginGoalDraft(_chat.Boundary, _chat.Revision, request.ExpectedRevision,
                        _provider!.Model, deadline);
                }
                deadline.ThrowIfCancellationRequested();
                ct.ThrowIfCancellationRequested();
            }

            var options = _provider! with { BeforeRequestAsync = BeforeRequestAsync };
            var provider = _portal == null ? host._createProvider(options) : new HttpChatProvider(_portal, options);
            TokenUsage? charge = null;
            int counts = 0;
            try
            {
                // A custom in-process provider has no HTTP hook. Reserve before entering its one call.
                if (provider is not HttpChatProvider) await BeforeRequestAsync(dispatch).ConfigureAwait(false);
                var result = await GoalDrafter.DraftAsync(provider, objective, _secrets, budget, usage =>
                {
                    if (Interlocked.Increment(ref counts) == 1) charge = usage;
                }, dispatch).ConfigureAwait(false);
                if (receipt == null || counts > 1) throw ContractChanged();
                return result;
            }
            finally
            {
                // Settlement belongs to the original dispatch even when its output is withheld.
                if (receipt != null && counts == 1 && charge != null && charge.Tier?.UnknownUsage != true &&
                    !host.Store.SettleGoalDraft(receipt, charge))
                    throw new InvalidOperationException("The draft usage could not be confirmed.");
            }
        }
    }
}
