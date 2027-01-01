using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal const string GoalContractRefusal =
        "Type goal contract commands at an idle private chat prompt with the saved model. Nothing was sent or changed.";

    // Test operators can supply a synthetic keyboard and host only on private, non-console streams.
    internal ITerminalReviewFixture? GoalFixture { get; init; }
    internal GoalContractHandler? GoalReview { get; init; }

    private async Task<bool> ContractGoalAsync(Conversation chat, GoalCommand command, SessionGoal? goal, CancellationToken token)
    {
        var host = _host;
        var editor = _editor;
        var fixture = GoalFixture;
        var settings = host.Settings;
        string? workspace = chat.Workspace, model = chat.Model, id = chat.Session?.Id;
        if (editor == null || _args.At(1) != null || _args.Json || _args.StreamJson ||
            _args.Keys.Any(key => key is "oneshot" or "query" or "query-file" or "yes" or "gateway" or "portal" or
                "model" or "provider" or "protocol" or "base-url" or "key-variable" or "reasoning") ||
            (fixture == null ? GoalReview != null || InputKeys != null || !ReferenceEquals(input, Console.In) ||
                !ReferenceEquals(output, Console.Out) || !ReferenceEquals(diagnostics, Console.Error) :
                InputKeys == null || ReferenceEquals(input, Console.In) || ReferenceEquals(output, Console.Out) ||
                    ReferenceEquals(diagnostics, Console.Error)))
            throw new InvalidOperationException(GoalContractRefusal);
        if (command.Action == GoalAction.ContractEdit && goal == null)
            throw new InvalidOperationException("Set a goal first with /goal set TEXT.");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = lifetime.Token;
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(_editor, editor) && ReferenceEquals(_host, host) &&
            PrivateWriteTerminal && !editor.Recalled && !editor.HasDraft && chat.Session?.Id == id &&
            chat.Model == model && chat.Workspace == workspace && !chat.SessionModel && chat.Reasoning == null && chat.Fast == null &&
            chat.Live == null && chat.Browser == null && chat.Rewind == null && chat.Mixture == null && chat.Permit == null &&
            chat.Held == null && chat.ReferenceDraft == null && chat.SendingBusyDraft == null && chat.Files.Count == 0 &&
            string.IsNullOrEmpty(chat.Skill) && (id == null || !chat.Parked.ContainsKey(id) && !chat.BusyDrafts.ContainsKey(id)) &&
            chat.Questions.Pending == null && !chat.Questions.Jobs.Rows.Any(job => !job.Result.IsCompleted) &&
            (fixture?.Foreground ?? TerminalReviewScreen.Attended);

        if (!Current()) throw new InvalidOperationException(GoalContractRefusal);
        var keys = editor.ReviewKeys;
        string profile = host.Profile.Name;
        var screen = new TerminalGoalScreen(diagnostics, keys, fixture, ct, Current, profile, host.RedactCredentials);
        var watcher = screen.WatchAsync(lifetime);
        bool resume = false;
        try
        {
            keys.Reviewing = true;
            editor.DiscardTypeahead();
            await ReviewAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { diagnostics.WriteLine("Goal review interrupted. Use /goal show to check the saved state."); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Provider failures, rejected drafts and private route details must not reach the prompt.
            diagnostics.WriteLine("Goal review stopped. Check the saved model, chat and /goal show before trying again.");
        }
        finally
        {
            await lifetime.CancelAsync();
            await watcher;
            try
            {
                if (fixture?.Foreground ?? TerminalReviewScreen.Attended)
                {
                    editor.DiscardTypeahead();
                    resume = true;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            finally { keys.Reviewing = false; }
        }
        if (!resume) diagnostics.WriteLine("Ending chat input because the foreground terminal is unavailable.");
        return resume;

        async Task ReviewAsync()
        {
            if (command.Action == GoalAction.Resume)
            {
                await RunTerminalGoalAsync(chat, command, goal!, screen, ct);
                return;
            }
            if (command.Action == GoalAction.Clear)
            {
                if (!await screen.ReviewAsync("Clear this goal, its criteria and its completion contract?",
                    $"Profile   {profile}\nChat   {id}\n\n{GoalText(goal)}", ct)) return;
                host.ClearGoal(id!, goal!.Revision);
                output.WriteLine("Goal cleared.");
                return;
            }

            // Ctrl+C interrupts an outstanding provider call without ending the conversation.
            SessionGoal? saved;
            lock (_turnLock) _turn = lifetime;
            try
            {
                if (id == null)
                {
                    host.ValidateNewGoalContract(command, model);
                    if (!await screen.ReviewAsync("Create an empty private chat for goal review?",
                        $"Profile   {profile}\nModel   {model ?? settings.Model}\nWorkspace   {workspace ?? "(none)"}\n\n" +
                        "An empty New chat will remain even if you decline or cancel later. This step sends nothing.", ct))
                        return;
                    if (!Current() || !ReferenceEquals(settings, host.Settings)) throw new InvalidOperationException();
                    host.ValidateNewGoalContract(command, model);
                    ct.ThrowIfCancellationRequested();
                    chat.Session = host.CreateInteractiveChat("New chat", workspace, model);
                    id = chat.Session.Id;
                    diagnostics.WriteLine("Session " + id);
                }

                var request = new GoalContractRequest(id, workspace, model, goal?.Revision ?? 0, command);
                GoalContractHandler review = GoalReview ?? host.ReviewGoalContractAsync;
                saved = await screen.ReviewedAsync(command.Action == GoalAction.Draft ? "goal_draft_send" : "goal_contract_save",
                    approval => review(request, Current, approval, ct));
            }
            finally { lock (_turnLock) _turn = null; }
            if (!Current()) throw new InvalidOperationException();
            if (saved == null)
            {
                output.WriteLine("Goal unchanged.");
                return;
            }
            if (saved.SessionId != id || saved.Status != GoalStatus.Paused)
                throw new InvalidOperationException();
            output.WriteLine(Clean(GoalText(saved)));
            if (command.Action == GoalAction.Start)
                await RunTerminalGoalAsync(chat, command, saved, screen, ct);
        }
    }
}
