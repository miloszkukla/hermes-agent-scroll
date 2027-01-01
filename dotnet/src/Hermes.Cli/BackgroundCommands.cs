using Hermes.Application;
using Hermes.Context;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static string JobLabel(SideJobKind kind) => kind == SideJobKind.Review ? "Review" : "Background job";

    private string[] CheckJob(BackgroundCommand request, bool active)
    {
        if (!Interactive || !LocalTerminal || !active && _editor?.RestoredSteering == true)
            throw new InvalidOperationException("Use an interactive terminal for background commands.");
        string[] secrets = TerminalSecrets();
        if (SecretRedactor.Redact(request.Value, secrets) != request.Value)
            throw new ArgumentException("Remove sensitive text before requesting a background job.");
        return secrets;
    }

    private async Task PrivateJobAsync(Conversation chat, string command, string argument, CancellationToken token,
        bool active = false)
    {
        try
        {
            var request = BackgroundCommand.Parse(command, argument);
            string[] secrets = CheckJob(request, active);
            if (!CanReviewLocalInput)
                throw new InvalidOperationException("Use a private local chat for this command.");
            if (request.Action is BackgroundAction.List or BackgroundAction.Show or BackgroundAction.Stop)
            {
                PrivateJobControl(chat.Session?.Id, request, secrets);
                return;
            }

            var kind = request.Action == BackgroundAction.Review ? SideJobKind.Review : SideJobKind.Background;
            if (chat.Session == null && kind == SideJobKind.Review)
                throw new InvalidOperationException("Send a message or resume a chat before asking for a review.");
            _host.Pause.EnsureRunning();
            chat.Session ??= _host.CreateChat(_args.Get("name"), chat.Workspace, chat.Model);
            var handle = await _host.StartSideJobAsync(chat.Session.Id, kind, request.Value,
                (proposal, ct) => proposal.ToolName == (kind == SideJobKind.Review ? "review" : "background")
                    ? ApproveTerminalSelectionAsync(proposal, ct) : Task.FromResult(false), token, chat.Model);
            if (handle == null)
            {
                diagnostics.WriteLine("Background job declined. Nothing was started.");
                return;
            }
            chat.Questions.Jobs.Track(new(handle.Id, JobLabel(kind), ObservePrivateJobAsync(handle.Completion, secrets)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine(ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException
                ? SafeError(ex) : "Background job unavailable. Check /bg --list before trying again.");
        }
    }

    private static TerminalJobResult SavedFinding(SideJobReceipt receipt, string[] secrets) =>
        new(receipt.Status.ToString().ToLowerInvariant(), receipt.Status == SideJobStatus.Completed
            ? TerminalText.Visible(receipt.Summary, secrets, 32_768, multiline: true) : null);

    private static async Task<TerminalJobResult> ObservePrivateJobAsync(Task<SideJobReceipt> completion, string[] secrets)
    {
        try { return SavedFinding(await completion.ConfigureAwait(false), secrets); }
        catch (OperationCanceledException) { return new("cancelled"); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new("unavailable. Check /bg --list."); }
    }

    private void PrivateJobControl(string? id, BackgroundCommand request, string[] secrets)
    {
        if (request.Action == BackgroundAction.List)
        {
            IReadOnlyList<SideJobReceipt> rows = id == null ? [] : _host.Store.SideJobs(id);
            if (rows.Count == 0) diagnostics.WriteLine("No background jobs for this chat.");
            foreach (var row in rows)
            {
                string model = TerminalText.Visible(row.Model, secrets);
                string calls = row.Requests == 1 ? "1 call" : $"{row.Requests} calls";
                diagnostics.WriteLine($"{JobLabel(row.Kind)} {row.Id}   {row.Status.ToString().ToLowerInvariant()}   {model}   " +
                    $"{row.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}   {calls}   {row.Usage.InputTokens} in · {row.Usage.OutputTokens} out");
            }
            return;
        }
        if (id == null || _host.Store.SideJob(id, request.Value) is not { } selected)
            throw new InvalidOperationException("No matching background job in this chat. Use the exact ID from /bg --list.");
        if (request.Action == BackgroundAction.Stop)
        {
            diagnostics.WriteLine(_host.TryStopSideJob(id, selected.Id)
                ? "Stop requested for background job " + selected.Id + "."
                : "This job is no longer active in this process. No stop was sent.");
            return;
        }
        diagnostics.WriteLine(TerminalJobs.Describe(JobLabel(selected.Kind), selected.Id, SavedFinding(selected, secrets)));
    }
}
