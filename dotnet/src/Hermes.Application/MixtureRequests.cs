using System.Text;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private async Task<string[]> QueryMixtureAsync(MixtureRun run, MixturePlan plan,
        MixtureBatch batch, ApprovalRequest reviewed)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token);
        limit.CancelAfter(MixturePhaseTimeout);
        var deadline = limit.Token;
        // A fixed two/three advisors or one aggregator. WhenAll preserves reviewed order
        // regardless of the order responses arrive. No automatic degraded/retry path.
        var calls = Enumerable.Range(batch.Start, batch.Count).Select(index =>
            Task.Run(() => SendMixtureAsync(run, plan, batch, reviewed, index, deadline), CancellationToken.None)).ToArray();
        var all = Task.WhenAll(calls);
        run.Pending = all;
        try
        {
            var replies = await all.WaitAsync(deadline).ConfigureAwait(false);
            deadline.ThrowIfCancellationRequested();
            return replies;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !run.Stop.IsCancellationRequested)
        {
            throw new TimeoutException("The mixture request timed out.");
        }
    }

    private async Task<string> SendMixtureAsync(MixtureRun run, MixturePlan plan, MixtureBatch batch,
        ApprovalRequest reviewed, int index, CancellationToken deadline)
    {
        deadline.ThrowIfCancellationRequested();
        var provider = _createProvider(plan.Options[index]);
        var output = new StringBuilder();
        TokenUsage? reported = null;
        bool invalid = false, succeeded = false;
        Hermes.Storage.MixtureRequest request;
        lock (_settingsLock)
        {
            if (reviewed != ReviewMixture(plan, batch, run.Lease, deadline)) throw MixtureChanged();
            run.Stop.Token.ThrowIfCancellationRequested();
            request = Store.BeginMixtureRequest(run.Lease!, index, deadline);
        }
        try
        {
            deadline.ThrowIfCancellationRequested();
            run.Stop.Token.ThrowIfCancellationRequested();
            var reply = provider is HttpChatProvider http
                ? await http.CompleteAccountedAsync(batch.Messages, Append, Charge, run.Dispatch.Token).ConfigureAwait(false)
                : await provider.CompleteAsync(batch.Messages, [], Append, Charge, run.Dispatch.Token).ConfigureAwait(false);
            deadline.ThrowIfCancellationRequested();
            if (invalid) throw new InvalidDataException();
            var answer = MixtureBatch.Visible(reply, output, plan.Secrets, deadline);
            succeeded = true;
            return answer;
        }
        finally
        {
            // Even a failed stream may have reported billable tokens. Never use the
            // operation cancellation token for this exact-once settlement.
            if (!Store.SettleMixtureRequest(request, succeeded, reported))
                throw new InvalidOperationException("The mixture receipt is no longer available.");
        }

        void Append(string text)
        {
            deadline.ThrowIfCancellationRequested();
            if (text.Length > MixtureBatch.ReplyBytes - output.Length)
            {
                invalid = true;
                throw new InvalidDataException();
            }
            output.Append(text);
        }

        void Charge(TokenUsage usage)
        {
            if (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.CachedTokens < 0 ||
                usage.InputTokens < usage.CachedTokens || Interlocked.CompareExchange(ref reported, usage, null) != null)
            {
                invalid = true;
                throw new InvalidDataException();
            }
        }
    }
}
