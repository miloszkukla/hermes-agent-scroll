using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    internal GoalRun BeginGoalRun(string id, long expectedRevision, int? maxTurns = null,
        (LiveBoundary Boundary, long Revision)? review = null) => Write(tx =>
    {
        if (review is { } held && (held.Boundary.SessionId != id || ReadLiveBoundary(tx, id) != held.Boundary ||
            MixtureRevision(tx, id) != held.Revision)) throw GoalChanged();
        var current = RequireGoal(tx, id, expectedRevision);
        if (current.Goal.Status != GoalStatus.Paused)
            throw new InvalidOperationException("Set or edit a goal before starting a new run.");
        if (ReadLoop(tx, id)?.Loop.Status == LoopStatus.Running)
            throw new InvalidOperationException("Pause the running loop before starting a goal.");
        if (HasHeldInput(tx, id)) throw HeldGoalInput();
        var goal = current.Goal;
        bool renew = maxTurns.HasValue || goal.TurnsUsed >= goal.MaxTurns;
        var active = goal with
        {
            Status = GoalStatus.Running, TurnsUsed = renew ? 0 : goal.TurnsUsed,
            MaxTurns = GoalBudget(maxTurns ?? goal.MaxTurns), Reason = null, Verdict = null, WaitSeconds = null
        };
        var lease = new GoalEntry(active, Guid.NewGuid().ToString("N"), Boundary: AutomationTail(tx, id));
        return AsGoalRun(SaveGoal(tx, current, lease));
    });

    /// <summary>Reserve one approved turn before dispatch, including one interrupted before its response is saved.</summary>
    internal GoalRun ChargeGoalTurn(GoalRun run) => Write(tx =>
    {
        var current = OwnedGoal(tx, run);
        var goal = current.Goal;
        if (current.StepId != null || goal.TurnsUsed >= goal.MaxTurns || AutomationTail(tx, goal.SessionId) != current.Boundary)
            throw GoalChanged();
        if (HasHeldInput(tx, goal.SessionId)) throw HeldGoalInput();
        var step = current with
        {
            StepId = Guid.NewGuid().ToString("N"),
            Goal = goal with { TurnsUsed = goal.TurnsUsed + 1, TotalTurns = checked(goal.TotalTurns + 1) }
        };
        return AsGoalRun(SaveGoal(tx, current, step));
    });

    internal GoalRun RecordGoalAnswer(GoalRun step, long answerSequence) => Write(tx =>
    {
        var current = OwnedGoal(tx, step);
        if (current.StepId == null || current.Goal.LastAnswerSequence > current.Boundary)
            throw GoalChanged();
        if (!CurrentAnswer(tx, current.Goal.SessionId, current.Boundary, answerSequence)) throw GoalChanged();
        var answered = current with { Goal = current.Goal with { LastAnswerSequence = answerSequence } };
        return AsGoalRun(SaveGoal(tx, current, answered));
    });

    internal GoalRun FinishGoalTurn(GoalRun step, string verdict, string reason, int? waitSeconds = null) => Write(tx =>
    {
        var current = OwnedGoal(tx, step);
        if (current.StepId == null || current.Goal.LastAnswerSequence is not long answer) throw GoalChanged();
        // A slow judgment cannot commit against a later turn in the conversation.
        if (!CurrentAnswer(tx, current.Goal.SessionId, current.Boundary, answer)) throw GoalChanged();
        if (verdict is not ("done" or "continue" or "blocked" or "needs_user" or "needs_external" or "wait" or "error"))
            throw new ArgumentException("Unknown goal verdict.", nameof(verdict));
        if (verdict == "wait" ? waitSeconds is not (>= 1 and <= 1800) : waitSeconds.HasValue)
            throw new ArgumentException("Only a wait verdict accepts a delay of 1–1,800 seconds.", nameof(waitSeconds));

        reason = AutomationText(reason);
        var status = verdict == "done" ? GoalStatus.Done : GoalStatus.Paused;
        if (verdict == "continue")
        {
            if (HasHeldInput(tx, current.Goal.SessionId)) reason = "Paused for queued input.";
            else if (current.Goal.TurnsUsed >= current.Goal.MaxTurns) reason = "Turn budget exhausted.";
            else status = GoalStatus.Running;
        }
        var goal = current.Goal with { Status = status, Verdict = verdict, Reason = reason, WaitSeconds = waitSeconds };
        var next = new GoalEntry(goal, status == GoalStatus.Running ? current.RunId : null, Boundary: answer);
        var saved = SaveGoal(tx, current, next);
        return new GoalRun(saved.Goal, step.RunId, null);
    });

    internal SessionGoal StopGoalRun(GoalRun run, string reason) => Write(tx =>
        PauseGoal(tx, OwnedGoal(tx, run), reason));

    private static GoalRun AsGoalRun(GoalEntry state) => new(state.Goal, state.RunId!, state.StepId);

    private GoalEntry OwnedGoal(SqliteTransaction tx, GoalRun run)
    {
        var current = RequireGoal(tx, run.Goal.SessionId, run.Goal.Revision, allowRunning: true);
        if (current.Goal.Status != GoalStatus.Running || current.RunId != run.RunId || current.StepId != run.StepId)
            throw GoalChanged();
        return current;
    }

    private static InvalidOperationException HeldGoalInput() =>
        new("Review the queued input before continuing the goal.");
}
