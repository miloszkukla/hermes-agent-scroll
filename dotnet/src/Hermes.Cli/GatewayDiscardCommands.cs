using Hermes.Context;
using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string DiscardRefusal =
        "Type /discard ADMISSION_ID at the idle prompt of a connected chat. Nothing was sent or changed.";

    private bool CanReviewDiscard => Interactive && LocalTerminal && !_args.Has("yes") && _args.Command != "ask" &&
        _editor?.RestoredSteering != true && (!ReferenceEquals(input, Console.In) || _editor != null);

    private void ShowUnknownAdmissions(IReadOnlyList<GatewayPending> pending, string[] secrets, bool interactive = true)
    {
        var lost = pending.Where(row => row.Status == "unknown").ToArray();
        if (lost.Length == 0) return;
        diagnostics.WriteLine("The gateway lost confirmation of these inputs. They may already have taken effect.");
        foreach (var row in lost)
        {
            string id = TerminalText.ValidId(row.AdmissionId) && SecretRedactor.Redact(row.AdmissionId, secrets) == row.AdmissionId
                ? row.AdmissionId : "[unavailable]";
            diagnostics.WriteLine($"Unknown   generation {row.ExecutionGeneration?.ToString() ?? "?"}   {id}");
        }
        diagnostics.WriteLine($"{pending.Count(row => row.Status == "queued")} waiting. Resolving a generation can start waiting work immediately.");
        diagnostics.WriteLine(interactive
            ? "Type /discard ADMISSION_ID to review the whole generation without replay."
            : "No message sent. Review with sessions discard SESSION_ID --gateway --admission ADMISSION_ID in a terminal.");
    }

    private async Task<int> GatewayDiscardAsync(GatewayClient client, ConnectedQueue queue, string admission, CancellationToken token)
    {
        if (!CanReviewDiscard)
        {
            diagnostics.WriteLine("Use an attended terminal with paste protection and without --yes to review lost turns.");
            return 2;
        }
        if (queue.UnconfirmedDiscard is { } previous)
            return await CheckDiscardAsync(client, queue, previous, token);
        string id = queue.Mount.Id;
        GatewayDiscardReview? review = null;
        try
        {
            if (!TerminalText.ValidId(admission))
            {
                diagnostics.WriteLine("Type /discard followed by exactly one admission ID.");
                return 2;
            }
            var snapshot = await client.ReadDiscardAsync(id, token);
            queue.Observe(snapshot);
            var secrets = TerminalSecrets();
            if (!snapshot.Unknown.Any(row => row.AdmissionId == admission))
            {
                ShowUnknownAdmissions([.. snapshot.Unknown, .. snapshot.Waiting], secrets);
                diagnostics.WriteLine("That exact ID is not an unknown admission of this chat. No change was sent.");
                return 1;
            }
            review = snapshot.Review(admission);
            if (client.ProfileId is not { Length: > 0 and <= 4096 } profile || !TerminalText.ValidId(client.InstanceId) ||
                !TerminalText.ValidId(id) || review.Group.Concat(review.Waiting).Any(row => !TerminalText.ValidId(row.AdmissionId)))
                throw new InvalidDataException();
            string details = $"Gateway profile   {LiteralForReview(profile, secrets)}\nOwner   {client.InstanceId}\n{review.Details}";
            if (SecretRedactor.Redact(details, secrets) != details)
            {
                diagnostics.WriteLine("The exact review contains sensitive data. No change was sent.");
                return 1;
            }
            PrintTerminalPreview(details);
            DiscardTerminalInput(token);
            if (!await ConfirmOnceAsync("Resolve this whole generation without replay?", token))
            {
                diagnostics.WriteLine("Cancelled. No change was sent.");
                return 1;
            }
            token.ThrowIfCancellationRequested();
            if (!CanReviewDiscard) throw new InvalidOperationException();
            // A lost response is ambiguous. Never repeat the write or assume that waiting work stayed parked.
            queue.Busy = true;
            queue.Seen = null;
            var receipt = await client.ResolveUnknownAsync(review, token);
            diagnostics.WriteLine($"Gateway confirmed {receipt.AdmissionId} as {receipt.Outcome}. No lost input was replayed.");
        }
        catch (GatewayDiscardUncertainException)
        {
            diagnostics.WriteLine("Discard result unknown. The gateway may have started other work. Nothing was retried.");
            if (!_args.GatewayDiscard && review != null)
            {
                queue.UnconfirmedDiscard = review;
                diagnostics.WriteLine("Type /discard to check the previous decision. This only reads receipts on the original connection.");
            }
            else diagnostics.WriteLine("Reopen this chat and check its state.");
            return 3;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine("Could not verify the lost turn or its current owner. Reopen the chat to review it. Nothing was retried.");
            return 1;
        }
        return await RefreshDiscardAsync(client, queue, token);
    }

    // Keep an ambiguous decision with its original mount. Even a different ID cannot turn
    // this check into another write. A subsequent decision always starts a fresh review.
    private async Task<int> CheckDiscardAsync(GatewayClient client, ConnectedQueue queue, GatewayDiscardReview review,
        CancellationToken token)
    {
        diagnostics.WriteLine($"Checking receipts for {review.AdmissionId} and its generation. No new decision will be sent.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            int unknown = 0;
            foreach (var member in review.Group)
            {
                var receipt = await client.ReadDiscardReceiptAsync(review, member.AdmissionId, limit.Token, sameMountOnly: true);
                diagnostics.WriteLine($"Receipt   {receipt.AdmissionId}   {receipt.Outcome ?? receipt.Status}");
                if (receipt.Status == "unknown") unknown++;
            }
            if (unknown != 0)
            {
                if (unknown != review.Group.Count) throw new InvalidDataException();
                var current = await client.ReadDiscardAsync(review.SessionId, limit.Token);
                var group = current.Unknown.Where(r => r.ExecutionGeneration == review.ExecutionGeneration);
                if (!group.Select(r => r.AdmissionId).SequenceEqual(review.Group.Select(r => r.AdmissionId)))
                    throw new InvalidDataException();
                queue.UnconfirmedDiscard = null;
                queue.Observe(current);
                diagnostics.WriteLine("The owner still reports this generation as unknown. Use /discard ADMISSION_ID for a new review.");
                return 1;
            }
            queue.UnconfirmedDiscard = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine("Could not verify all receipts on the original connection. Reopen this chat on the original gateway. Nothing was retried.");
            return 3;
        }
        return await RefreshDiscardAsync(client, queue, token);
    }

    private async Task<int> RefreshDiscardAsync(GatewayClient client, ConnectedQueue queue, CancellationToken token)
    {
        try
        {
            var current = await client.ReadDiscardAsync(queue.Mount.Id, token);
            queue.Observe(current);
            if (current.Unknown.Count != 0)
                ShowUnknownAdmissions([.. current.Unknown, .. current.Waiting], TerminalSecrets());
            else
                diagnostics.WriteLine($"No unknown admissions. {current.Waiting.Count} waiting." +
                    (current.QueueHeld ? " Queue held." : ""));
            diagnostics.WriteLine("Reopen the chat to see any new replies.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine("Resolution confirmed. Could not refresh the queue. Reopen this chat before sending more.");
        }
        return 0;
    }
}
