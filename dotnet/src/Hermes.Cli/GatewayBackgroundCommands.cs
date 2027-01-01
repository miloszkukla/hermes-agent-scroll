using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task GatewayJobAsync(GatewayClient client, TerminalSideQuestions questions, string id, string command,
        string argument, CancellationToken token, bool active = false)
    {
        try
        {
            var request = BackgroundCommand.Parse(command, argument);
            string[] secrets = CheckJob(request, active);
            var jobs = questions.Jobs;
            if (request.Action is BackgroundAction.List or BackgroundAction.Show or BackgroundAction.Stop)
            {
                await GatewayJobControlAsync(jobs, request, token);
                return;
            }

            var prepared = client.PrepareBackground(id, request.Value, request.Action == BackgroundAction.Review);
            if (!await ApproveTerminalSelectionAsync(GatewayJobConsent(prepared, secrets), token))
            {
                diagnostics.WriteLine("Background job declined. No request was sent.");
                return;
            }
            token.ThrowIfCancellationRequested();
            // The chat owns this wait. A foreground turn ending must neither cancel it nor wait for its receipt.
            var waiting = CancellationTokenSource.CreateLinkedTokenSource(questions.Lifetime);
            var admitted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = client.RunBackgroundAsync(prepared, waiting.Token, key => admitted.TrySetResult(key));
            jobs.Track(new("", prepared.Review ? "Review" : "Background job",
                ObserveGatewayJobAsync(running, waiting.Token, secrets), waiting, admitted.Task,
                prepared.CanCancel ? (key, ct) => client.CancelBackgroundAsync(prepared, key, ct) : null));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine(ex switch
            {
                NotSupportedException => "This gateway does not support that background operation in this chat.",
                ArgumentException or InvalidOperationException => SafeError(ex),
                _ => "The gateway did not confirm the background operation. No automatic retry."
            });
        }
    }

    private static ApprovalRequest GatewayJobConsent(GatewayBackgroundRequest request, string[] secrets)
    {
        string Field(string value)
        {
            if (SecretRedactor.Redact(value, secrets) != value)
                throw new InvalidOperationException("The selected gateway details contain sensitive text. Review the connection first.");
            return JsonSerializer.Serialize(value);
        }

        string action = request.Review ? "review" : "background";
        var details = new StringBuilder()
            .AppendLine($"Gateway   {Field(request.Endpoint)}")
            .AppendLine($"Profile   {Field(request.Profile)}   Scope   {Field(request.Scope)}")
            .AppendLine($"Session   {Field(request.SessionId)}")
            .AppendLine($"Workspace   {Field(request.Workspace ?? "(owner selected)")}")
            .AppendLine("The owner chooses the model. Additional provider charges may apply.");
        if (request.PrivateReply)
        {
            details.AppendLine("The native owner can read and search project files. File contents may leave the server.")
                .AppendLine("The reply goes to this subscription only. You can request cancellation with /bg --stop ID.");
            if (request.Review) details.AppendLine("The owner also sends recent saved conversation text to its reviewer.");
        }
        else
        {
            details.AppendLine("The original gateway may use its enabled tools, edit files, run commands and save a separate chat.")
                .AppendLine("Other viewers may receive the result. /bg --stop ID only stops waiting in this terminal.");
        }
        details.AppendLine().Append(request.Review ? "Review focus   " : "Task   ").Append(Field(request.Text));
        return new(action, $"Start a gateway {action} task?", details.ToString());
    }

    private static async Task<TerminalJobResult> ObserveGatewayJobAsync(Task<GatewayBackgroundAnswer> running,
        CancellationToken waiting, string[] secrets)
    {
        try
        {
            var answer = await running.ConfigureAwait(false);
            if (answer.Silent) return new("completed without a visible reply");
            return new("completed", TerminalText.Visible(answer.Text, secrets, 16_384, multiline: true));
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
            return new("stopped waiting. The gateway may continue.");
        }
        catch (OperationCanceledException) { return new("cancelled by the gateway"); }
        catch (NotSupportedException) { return new("unsupported by this gateway"); }
        catch (GatewayRpcException) { return new("declined by the gateway"); }
        catch (GatewayBackgroundException) { return new("unconfirmed. The job may still run. No automatic retry."); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new("result unavailable"); }
    }

    private async Task GatewayJobControlAsync(TerminalJobs jobs, BackgroundCommand request, CancellationToken token)
    {
        jobs.Publish();
        if (request.Action == BackgroundAction.List)
        {
            diagnostics.WriteLine("Gateway jobs in this terminal only.");
            if (jobs.Rows.Count == 0) diagnostics.WriteLine("No background jobs for this chat.");
            foreach (var row in jobs.Rows.Reverse())
                diagnostics.WriteLine($"{row.Label} {row.Id}   {row.Status.Status}");
            return;
        }
        var job = jobs.Rows.SingleOrDefault(item => item.Id == request.Value) ??
            throw new InvalidOperationException("No matching gateway job here. Use the exact ID from /bg --list.");
        if (request.Action == BackgroundAction.Show)
        {
            diagnostics.WriteLine(TerminalJobs.Describe(job.Label, job.Id, job.Status));
            return;
        }
        if (job.Result.IsCompleted)
            diagnostics.WriteLine("This job is no longer active. No stop was sent.");
        else if (job.Stop is { } stop)
            diagnostics.WriteLine(await stop(job.Id, token) ? "The gateway accepted the stop for " + job.Id + "." :
                "The job completed before it could be stopped.");
        else
        {
            job.Release();
            diagnostics.WriteLine("Stopped waiting in this terminal. No stop was sent to the owner.");
        }
    }
}
