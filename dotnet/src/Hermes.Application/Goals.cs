using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

public sealed record GoalOutcome(SessionGoal Goal, ChatMessage? Answer);
public enum GoalPhase { Acting, Checking, Settled }
public sealed record GoalProgress(SessionGoal Goal, GoalPhase Phase);

public sealed partial class AgentHost
{
    public const int DefaultGoalTurns = 5;
    private const string InterruptedGoal = "Interrupted. Inspect the last turn for unfinished actions before resuming.";

    /// <summary>Reading progress cannot authorize a continuation. A dead owner's last charge is still counted.</summary>
    public SessionGoal? CurrentGoal(string id)
    {
        var goal = Store.GetGoal(id);
        return goal is { Status: GoalStatus.Running } && !ChatInUse("goal\0" + id)
            ? goal with { Status = GoalStatus.Paused, Reason = InterruptedGoal } : goal;
    }

    private SessionGoal? EditableGoal(string id, long revision)
    {
        var current = Store.GetGoal(id);
        if ((current?.Revision ?? 0) != revision)
            throw new InvalidOperationException("The goal changed. Review its latest version.");
        // Only a new, explicit operation under the same exclusive session lease
        // can revoke the orphaned run ID left by a previous process.
        return current is { Status: GoalStatus.Running }
            ? Store.PauseGoal(id, revision, InterruptedGoal) : current;
    }

    public void ValidateGoal(string objective, IReadOnlyList<string> criteria)
    {
        _ = GoalJudge.Start(objective, criteria, false);
        string[] secrets;
        lock (_settingsLock) secrets = KnownSecrets(_settings, _temporaryKey);
        if (SecretRedactor.Redact(objective, secrets) != objective ||
            criteria.Any(item => SecretRedactor.Redact(item, secrets) != item))
            throw new ArgumentException("Remove credentials from the goal and its success criteria before saving.");
    }

    public SessionGoal SaveGoal(string id, long expectedRevision, string objective, IReadOnlyList<string> criteria,
        int maxTurns = DefaultGoalTurns, bool replace = false)
    {
        using var lease = Claim(id);
        criteria = criteria.ToArray();
        ValidateGoal(objective, criteria);
        var current = EditableGoal(id, expectedRevision);
        return current == null || replace ? Store.SetGoal(id, objective, maxTurns, criteria, current?.Revision ?? 0)
            : Store.EditGoal(id, current.Revision, objective, criteria, maxTurns);
    }

    public void ClearGoal(string id, long expectedRevision)
    {
        using var lease = Claim(id);
        var current = EditableGoal(id, expectedRevision) ?? throw new InvalidOperationException("No goal is set.");
        Store.ClearGoal(id, current.Revision);
    }

    /// <summary>Revoke only the run the operator saw. Its owner checks the stored status during work and before continuing.</summary>
    public SessionGoal PauseGoal(string id, long expectedRevision) =>
        Store.PauseGoal(id, expectedRevision, "Paused by the operator. Check the last turn before resuming.");

    private ApprovalRequest ReviewGoal(SessionGoal goal, AutomationRoute route, int turns)
    {
        var text = DescribeRoute(route) +
            $"Up to {turns} agent {(turns == 1 ? "turn" : "turns")}, each with up to {route.Settings.MaxIterations} tool rounds and one separate " +
            "model check of the latest reply. This can incur provider charges. Tool approvals still apply. " +
            "Only the selected provider will run the main turns and checks.\n\n" +
            (goal.TotalTurns > 0 ? $"Previously charged turns   {goal.TotalTurns}\nReview any interrupted effects before continuing.\n\n" : "") +
            $"Goal\n{goal.Objective}";
        if (goal.Criteria.Count > 0) text += "\n\nSuccess criteria\n" +
            string.Join("\n", goal.Criteria.Select((criterion, index) => $"{index + 1}. {criterion}"));
        if (goal.Contract != null)
        {
            text = $"Profile   {Profile.Name}\n" + text + "\n\nCompletion contract\n" + goal.Contract.Describe() +
                "\n\nVerification describes evidence. It does not authorize a command. " +
                "The agent and evaluator receive all of these fields. Tool approvals still apply.";
            return new("goal_contract_run", "Run this goal with the reviewed contract?", ContractText(text, route.Secrets));
        }
        return new("goal_run", goal.TotalTurns == 0 ? "Start this goal?" : "Resume this goal?", SecretRedactor.Redact(text, route.Secrets));
    }

    /// <summary>One approved foreground run, including the tool-free checks between turns. Never drains the user queue.</summary>
    public async Task<GoalOutcome?> RunGoalAsync(string id, long expectedRevision, TurnCallbacks callbacks,
        CancellationToken token = default, Action<GoalProgress>? progress = null, int? additionalTurns = null)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        if (callbacks.Approve == null || callbacks.Steering != null)
            throw new InvalidOperationException("Run a goal in an interactive client. Pause before steering.");
        using var lease = Claim(id);
        if (Store.GetGoal(id) is { Status: GoalStatus.Running, Contract: not null })
            throw new InvalidOperationException("Pause the interrupted goal explicitly before reviewing its contract.");
        var goal = EditableGoal(id, expectedRevision) ?? throw new InvalidOperationException("Set a goal first.");
        if (goal.Status != GoalStatus.Paused) throw new InvalidOperationException("Edit the completed goal to start a new round.");
        var session = Store.Get(id) ?? throw new InvalidOperationException("Chat not found.");
        if (Store.QueuedInputs(id).Count != 0)
            throw new InvalidOperationException("Review the queued input before continuing the goal.");
        var review = goal.Contract == null ? null : ContractRunBoundary(id);
        var route = AutomationDestination(session, callbacks.Personality);
        if (goal.Contract != null)
            GoalJudge.ValidateContractBudget(goal.Objective, goal.Criteria, goal.Contract, route.Secrets,
                route.Settings.ContextWindow - route.Provider.MaxOutputTokens);
        var start = GoalJudge.Start(goal.Objective, goal.Criteria, goal.TotalTurns > 0, route.Secrets, goal.Contract);
        if (additionalTurns is < 1 or > 250)
            throw new ArgumentOutOfRangeException(nameof(additionalTurns), "Choose a goal budget of 1–250 turns.");
        int remaining = additionalTurns ?? (goal.TurnsUsed >= goal.MaxTurns ? goal.MaxTurns : goal.MaxTurns - goal.TurnsUsed);
        if (!await callbacks.Approve(ReviewGoal(goal, route, remaining), token).ConfigureAwait(false)) return null;
        if (review != null && ContractRunBoundary(id) != review) throw ContractChanged();
        AdmitAutomation(session, route, token);
        try
        {
            using var ownership = Claim("goal\0" + id);
            if (Store.GetLoop(id) is { Status: LoopStatus.Running } orphan)
                Store.PauseLoop(id, orphan.Revision, InterruptedLoop);
            var run = Store.BeginGoalRun(id, goal.Revision, additionalTurns, review);
            return await ExecuteGoalAsync(run, route, start, callbacks, progress, token).ConfigureAwait(false);
        }
        finally { lock (_settingsLock) _runningAutomations--; }
    }

    private async Task<GoalOutcome> ExecuteGoalAsync(GoalRun run, AutomationRoute route, string input, TurnCallbacks callbacks,
        Action<GoalProgress>? progress, CancellationToken token)
    {
        string id = run.Goal.SessionId;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool Active() => Store.GetGoal(id)?.Status == GoalStatus.Running;
        var monitoring = WatchAutomationAsync(Active, stop);
        var ct = stop.Token;
        var interaction = new AutomaticTurn(Active);
        var turn = interaction.Callbacks(callbacks, route.Personality);
        ChatMessage? reply = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                CheckAutomationDestination(id, route);
                // One admitted step includes the bounded evaluation of its answer.
                if (Pause.IsPaused)
                {
                    var held = Store.StopGoalRun(run, DispatchHold);
                    progress?.Invoke(new(held, GoalPhase.Settled));
                    return new(held, reply);
                }
                run = Store.ChargeGoalTurn(run);
                progress?.Invoke(new(run.Goal, GoalPhase.Acting));
                ct.ThrowIfCancellationRequested();
                if (Store.GetGoal(id)?.Revision != run.Goal.Revision) throw new OperationCanceledException(ct);
                reply = await SendClaimedAsync(id, input, turn, null, ct, false, null, false,
                    null, null, route.Settings, null, route.Provider).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (reply.IsError) throw new InvalidDataException("The goal turn did not finish successfully.");
                run = Store.RecordGoalAnswer(run, reply.Sequence);
                if (interaction.Declined || Store.QueuedInputs(id).Count != 0)
                {
                    var paused = Store.StopGoalRun(run, interaction.Declined
                        ? "An action or question was declined. Review the result before continuing." : "Paused for queued input.");
                    progress?.Invoke(new(paused, GoalPhase.Settled));
                    return new(paused, reply);
                }
                progress?.Invoke(new(run.Goal, GoalPhase.Checking));
                CheckAutomationDestination(id, route);
                if (Store.GetGoal(id)?.Revision != run.Goal.Revision) throw new OperationCanceledException(ct);
                var verdict = await CheckReportAsync(id, run.Goal.Objective, run.Goal.Criteria,
                    reply, route, callbacks.Usage, ct, run.Goal.Contract).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                run = Store.FinishGoalTurn(run, verdict.Verdict, verdict.Reason, verdict.WaitSeconds);
                if (run.Goal.Status != GoalStatus.Running)
                {
                    progress?.Invoke(new(run.Goal, GoalPhase.Settled));
                    return new(run.Goal, reply);
                }
                input = GoalJudge.Continuation(run.Goal.Objective, run.Goal.Criteria, route.Secrets, run.Goal.Contract);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                Store.StopGoalRun(run, ct.IsCancellationRequested ? InterruptedGoal :
                    "The run stopped before a reliable decision. Review the chat before resuming.");
            }
            catch (InvalidOperationException)
            {
                // Read after the failed write transaction has unwound. A peer's
                // pause must retain its reason, even between two status polls.
                if (Store.GetGoal(id)?.Revision == run.Goal.Revision) throw;
                if (ex is not OperationCanceledException)
                    throw new OperationCanceledException("Goal paused by another client.", ex, ct);
            }
            throw;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await monitoring.ConfigureAwait(false);
        }
    }

}
