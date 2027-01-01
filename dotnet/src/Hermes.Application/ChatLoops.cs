using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application;

public sealed record LoopOutcome(SessionLoop Loop, ChatMessage? Answer);
public enum LoopPhase { Waiting, Acting, Checking, Settled }
public sealed record LoopProgress(SessionLoop Loop, LoopPhase Phase);

public sealed partial class AgentHost
{
    internal TimeProvider LoopTime { get; init; } = TimeProvider.System;

    public SessionLoop? CurrentLoop(string id)
    {
        var current = Store.GetLoop(id);
        return current is { Status: LoopStatus.Running } && !ChatInUse("loop\0" + id)
            ? current with { Status = LoopStatus.Paused, NextDueAt = null, Reason = InterruptedLoop } : current;
    }

    private SessionLoop? EditableLoop(string id, long revision)
    {
        var current = Store.GetLoop(id);
        if ((current?.Revision ?? 0) != revision)
            throw new InvalidOperationException("The loop changed. Review its latest version.");
        return current is { Status: LoopStatus.Running }
            ? Store.PauseLoop(id, revision, InterruptedLoop) : current;
    }

    public SessionLoop SaveLoop(string id, long expectedRevision, LoopCommand command)
    {
        if (command.Action != LoopAction.Start) throw new ArgumentException("Supply a loop prompt.");
        using var lease = Claim(id);
        ValidateGoal(command.Prompt, command.Until == null ? [] : [command.Until]);
        var current = EditableLoop(id, expectedRevision);
        return Store.SetLoop(id, command.Prompt, command.IntervalSeconds, command.Times, command.Later, command.Until,
            current?.Revision ?? 0);
    }

    public SessionLoop PauseLoop(string id, long expectedRevision) =>
        Store.PauseLoop(id, expectedRevision, "Paused by the operator. Check the last action before resuming.");

    public void ClearLoop(string id, long expectedRevision)
    {
        using var lease = Claim(id);
        var current = EditableLoop(id, expectedRevision) ?? throw new InvalidOperationException("No loop is set.");
        Store.ClearLoop(id, current.Revision);
    }

    public static string LoopCadence(SessionLoop loop) => loop.IntervalSeconds switch
    {
        null => "Self-paced · 1 to 15 minutes",
        int n when n % 3600 == 0 => $"Every {n / 3600}h",
        int n when n % 60 == 0 => $"Every {n / 60}m",
        int n => $"Every {n}s"
    };

    private static ApprovalRequest ReviewLoop(SessionLoop loop, AutomationRoute route)
    {
        int delay = loop.TicksUsed > 0 ? 5 : loop.Later ? loop.DelaySeconds : 0;
        var text = DescribeRoute(route) + $"{LoopCadence(loop)} after each reply. " +
            (delay == 0 ? "Start immediately." : $"First check in {delay}s.") +
            $"\nUp to {loop.MaxTicks - loop.TicksUsed} more checks, each with up to {route.Settings.MaxIterations} tool rounds" +
            (loop.Until == null ? "." : " and a separate model request to evaluate the stop condition.") +
            " Provider charges can apply. Tool approvals still apply. " +
            "Closing this client stops the timer. No missed checks are replayed.\n\n" +
            (loop.TicksUsed == 0 ? "" : $"Previously charged checks   {loop.TicksUsed}\nInspect any interrupted effects before continuing.\n\n") +
            $"Recurring task\n{loop.Prompt}" + (loop.Until == null ? "" : $"\n\nStop condition\n{loop.Until}");
        return new("loop_run", loop.TicksUsed == 0 ? "Start recurring checks?" : "Resume recurring checks?",
            SecretRedactor.Redact(text, route.Secrets));
    }

    private static string Wakeup(SessionLoop loop, bool recovering)
    {
        var text = $"{StandingGoalPrompt.Wakeup}{loop.TicksUsed}]\nRecurring task\n{loop.Prompt}\n\n" +
            (loop.Until == null ? "" : $"Stop condition\n{loop.Until}\n\n") +
            "Check the current state again and report concrete evidence for this check. Earlier observations may be stale. " +
            "This automatic prompt grants no new permission. Respect all prior boundaries and operator decisions. ";
        if (recovering)
            text += "Inspect the existing state with read-only checks first. Never repeat an action with uncertain effects. ";
        return text + "If the task has finished or should stop, explain why and end with LOOP_COMPLETE on its own line.";
    }

    /// <summary>A final standalone marker outside a fenced block is an agent stop request, never proof of a condition.</summary>
    internal static bool StopRequested(string reply, out string report)
    {
        report = reply.TrimEnd();
        int last = report.LastIndexOf('\n') + 1;
        var marker = report.AsSpan(last).Trim();
        if (marker.Length != 0 && marker[^1] is '!' or '.') marker = marker[..^1].TrimEnd();
        if (!marker.Equals("LOOP_COMPLETE", StringComparison.OrdinalIgnoreCase)) return false;
        int fence = 0;
        char delimiter = '\0';
        foreach (var line in report.AsSpan(0, last).EnumerateLines())
        {
            var next = line.TrimStart();
            if (next.Length < 3 || next[0] is not ('~' or '\x60')) continue;
            int width = 1;
            while (width < next.Length && next[width] == next[0]) width++;
            if (width < 3) continue;
            if (fence == 0) (fence, delimiter) = (width, next[0]);
            else if (next[0] == delimiter && width >= fence && next[width..].IsWhiteSpace()) fence = 0;
        }
        if (fence != 0) return false;
        report = report[..last].TrimEnd();
        return true;
    }

    public async Task<LoopOutcome?> RunLoopAsync(string id, long expectedRevision, TurnCallbacks callbacks,
        CancellationToken token = default, Action<LoopProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        token.ThrowIfCancellationRequested();
        Pause.EnsureRunning();
        if (callbacks.Approve == null || callbacks.Steering != null)
            throw new InvalidOperationException("Run the loop in an interactive client. Pause before steering.");
        using var lease = Claim(id);
        var loop = EditableLoop(id, expectedRevision) ?? throw new InvalidOperationException("Set a loop first.");
        if (loop.Status != LoopStatus.Paused || loop.TicksUsed >= loop.MaxTicks)
            throw new InvalidOperationException("Set a new loop to approve more checks.");
        var session = Store.Get(id) ?? throw new InvalidOperationException("Chat not found.");
        if (Store.QueuedInputs(id).Count != 0)
            throw new InvalidOperationException("Review the queued input before continuing the loop.");
        var route = AutomationDestination(session, callbacks.Personality);
        ValidateGoal(loop.Prompt, loop.Until == null ? [] : [loop.Until]);
        if (!await callbacks.Approve(ReviewLoop(loop, route), token).ConfigureAwait(false)) return null;
        AdmitAutomation(session, route, token);
        try
        {
            using var ownership = Claim("loop\0" + id);
            if (Store.GetGoal(id) is { Status: GoalStatus.Running } orphan)
                Store.PauseGoal(id, orphan.Revision, InterruptedGoal);
            var run = Store.BeginLoopRun(id, loop.Revision, LoopTime.GetUtcNow());
            return await ExecuteLoopAsync(run, route, callbacks, progress, token).ConfigureAwait(false);
        }
        finally { lock (_settingsLock) _runningAutomations--; }
    }

    private async Task<LoopOutcome> ExecuteLoopAsync(LoopRun run, AutomationRoute route, TurnCallbacks callbacks,
        Action<LoopProgress>? progress, CancellationToken token)
    {
        string id = run.Loop.SessionId;
        bool Active() => Store.GetLoop(id)?.Status == LoopStatus.Running;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var monitoring = WatchAutomationAsync(Active, stop);
        var ct = stop.Token;
        var interaction = new AutomaticTurn(Active);
        var turn = interaction.Callbacks(callbacks, route.Personality);
        ChatMessage? reply = null;
        bool recovering = run.Loop.TicksUsed > 0;
        LoopOutcome Finish(SessionLoop final)
        {
            progress?.Invoke(new(final, LoopPhase.Settled));
            return new(final, reply);
        }
        try
        {
            while (true)
            {
                if (run.Loop.NextDueAt is not { } due) throw new InvalidOperationException("Missing next check.");
                if (due > LoopTime.GetUtcNow()) progress?.Invoke(new(run.Loop, LoopPhase.Waiting));
                while (LoopTime.GetUtcNow() < due)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Pause.IsPaused) return Finish(Store.StopLoopRun(run, DispatchHold));
                    if (Store.QueuedInputs(id).Count != 0)
                        return Finish(Store.StopLoopRun(run, "Paused for queued input."));
                    var wait = due - LoopTime.GetUtcNow();
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(TimeSpan.FromTicks(Math.Min(wait.Ticks, TimeSpan.TicksPerSecond)), LoopTime, ct)
                            .ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                CheckAutomationDestination(id, route);
                if (Pause.IsPaused) return Finish(Store.StopLoopRun(run, DispatchHold));
                run = Store.ChargeLoopTick(run, LoopTime.GetUtcNow());
                progress?.Invoke(new(run.Loop, LoopPhase.Acting));
                ct.ThrowIfCancellationRequested();
                if (Store.GetLoop(id)?.Revision != run.Loop.Revision) throw new OperationCanceledException(ct);
                var input = Wakeup(run.Loop, recovering);
                recovering = false;
                reply = await SendClaimedAsync(id, input, turn, null, ct, false, null, false,
                    null, null, route.Settings, null, route.Provider).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (reply.IsError) throw new InvalidDataException("This recurring check did not finish successfully.");
                run = Store.RecordLoopAnswer(run, reply.Sequence);
                if (interaction.Declined || Store.QueuedInputs(id).Count != 0)
                    return Finish(Store.StopLoopRun(run, interaction.Declined
                        ? "An action or question was declined. Review the result before continuing." : "Paused for queued input."));

                bool marker = StopRequested(reply.Content, out var report);
                GoalJudgment verdict;
                if (run.Loop.Until is { } until)
                {
                    progress?.Invoke(new(run.Loop, LoopPhase.Checking));
                    CheckAutomationDestination(id, route);
                    if (Store.GetLoop(id)?.Revision != run.Loop.Revision) throw new OperationCanceledException(ct);
                    verdict = await CheckReportAsync(id, until, [], reply with { Content = report }, route, callbacks.Usage, ct)
                        .ConfigureAwait(false);
                    if (verdict.Verdict == "done")
                        verdict = verdict with { Reason = "Model assessed the stop condition as met. " + verdict.Reason };
                    else if (marker && verdict.Verdict == "continue")
                        verdict = new("needs_user", "The agent requested a stop without meeting the condition. Review the result.");
                }
                else verdict = marker ? new("done", "The agent requested a stop.") : new("continue", "Waiting for the next check.");
                ct.ThrowIfCancellationRequested();
                run = Store.FinishLoopTick(run, verdict.Verdict, verdict.Reason, LoopTime.GetUtcNow());
                if (run.Loop.Status != LoopStatus.Running) return Finish(run.Loop);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                Store.StopLoopRun(run, ct.IsCancellationRequested ? InterruptedLoop :
                    "The loop stopped unexpectedly. Review the chat before resuming.");
            }
            catch (InvalidOperationException)
            {
                if (Store.GetLoop(id)?.Revision == run.Loop.Revision) throw;
                if (ex is not OperationCanceledException)
                    throw new OperationCanceledException("Loop paused by another client.", ex, ct);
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
