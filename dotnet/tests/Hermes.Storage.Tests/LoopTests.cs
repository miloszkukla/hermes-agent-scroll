using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage.Tests;

public sealed class LoopTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2031, 7, 9, 12, 0, 0, TimeSpan.FromHours(2));
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesLoop-");
    private readonly SessionStore _store;
    private readonly string _id;
    private string Database => Path.Combine(_root.FullName, "conversations.db");

    public LoopTests()
    {
        _store = new SessionStore(Database, "work");
        _id = _store.Create("Task").Id;
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }

    private LoopRun Begin(int? interval = 30, int maxTicks = 3, bool later = false)
    {
        var loop = _store.SetLoop(_id, "Report the status", interval, maxTicks, later, "All checks passed");
        return _store.BeginLoopRun(_id, loop.Revision, Start);
    }

    private LoopRun Answer(LoopRun run, string report = "Check pending")
    {
        var tick = _store.ChargeLoopTick(run, run.Loop.NextDueAt);
        var rows = _store.AppendBatch(_id, [new("user", "Run check"), new("assistant", report)]);
        return _store.RecordLoopAnswer(tick, rows[^1].Sequence);
    }

    [Fact]
    public void OlderProfilesKeepHistoryAndDraftsAndGainAnInitiallyPausedSchedule()
    {
        var prior = _store.Append(_id, new("user", "Earlier message"));
        _store.SaveDraft(_id, "Manual draft");
        var before = _store.Get(_id);
        _store.Dispose();
        using (var db = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            db.Open();
            using var drop = db.CreateCommand();
            drop.CommandText = "DROP TABLE session_loops";
            drop.ExecuteNonQuery();
        }
        using var upgraded = new SessionStore(Database, "work");
        Assert.Null(upgraded.GetLoop(_id));
        var loop = upgraded.SetLoop(_id, " Status ", 120, 4, later: true, until: " All checks pass ");
        Assert.Equal(_id, loop.SessionId);
        Assert.Equal("Status", loop.Prompt);
        Assert.Equal("All checks pass", loop.Until);
        Assert.Equal(LoopStatus.Paused, loop.Status);
        Assert.Equal(0, loop.TicksUsed);
        Assert.Equal(4, loop.MaxTicks);
        Assert.True(loop.Later);
        Assert.Equal(120, loop.IntervalSeconds);
        Assert.Equal(120, loop.DelaySeconds);
        Assert.Null(loop.NextDueAt);
        Assert.Null(loop.LastFiredAt);
        Assert.Null(loop.LastAnswerSequence);
        Assert.Equal(loop, upgraded.GetLoop(_id));
        Assert.Equal(before, upgraded.Get(_id));
        Assert.Equal(prior, Assert.Single(upgraded.Messages(_id)));
        Assert.Empty(upgraded.Search(loop.Prompt));
    }

    [Theory]
    [InlineData(30, false, 0)]
    [InlineData(30, true, 30)]
    [InlineData(86400, true, 86400)]
    [InlineData(null, false, 0)]
    [InlineData(null, true, 60)]
    public void OnlyOneDueTickCanBeChargedAndOverdueWorkNeverCatchesUp(int? interval, bool later, int firstDelay)
    {
        var run = Begin(interval, later: later);
        var due = Start.AddSeconds(firstDelay);
        Assert.Equal(LoopStatus.Running, run.Loop.Status);
        Assert.Equal(due, run.Loop.NextDueAt);
        Assert.Equal(TimeSpan.Zero, run.Loop.NextDueAt!.Value.Offset);
        Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(run, due.AddTicks(-1)));
        Assert.Equal(run.Loop, _store.GetLoop(_id));
        var fired = due.AddDays(2);
        var tick = _store.ChargeLoopTick(run, fired);
        Assert.NotNull(tick.TickId);
        Assert.Equal(1, tick.Loop.TicksUsed);
        Assert.Equal(fired, tick.Loop.LastFiredAt);
        Assert.Null(tick.Loop.NextDueAt);
        Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(run, fired));
        Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(tick, fired.AddDays(2)));
        Assert.Throws<InvalidOperationException>(() => _store.FinishLoopTick(tick, "done", "No answer"));
        var row = _store.Append(_id, new("assistant", "Checking"));
        var answered = _store.RecordLoopAnswer(tick, row.Sequence);
        Assert.Equal(row.Sequence, answered.Loop.LastAnswerSequence);
        var end = fired.AddHours(1);
        var next = _store.FinishLoopTick(answered, "continue", "Keep checking", end);
        Assert.Null(next.TickId);
        Assert.Equal(run.RunId, next.RunId);
        Assert.Equal(end.AddSeconds(interval ?? 60), next.Loop.NextDueAt);
        Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(next, end));
    }

    [Fact]
    public void SelfPacedBackoffIgnoresClocksDurationsCaseAndWhitespaceAndResetsWhenTheReportChanges()
    {
        var run = Begin(null, 10);
        int[] delays = [60, 120, 240, 480, 900, 900, 60, 120];
        for (int i = 0; i < delays.Length; i++)
        {
            string report = i < 6
                ? i == 0 ? "CHECKED at 13:15 on 2031-07-09 after 5.2 seconds. Two left."
                    : $"checked  at 14:01:0{i} on 2031-07-10 after {i}min.  Two left."
                : "Only one remains.";
            var finished = run.Loop.NextDueAt!.Value.AddSeconds(12);
            run = _store.FinishLoopTick(Answer(run, report), "continue", "More to do", finished);
            Assert.Equal(delays[i], run.Loop.DelaySeconds);
            Assert.Equal(finished.AddSeconds(delays[i]), run.Loop.NextDueAt);
            Assert.Equal(run.Loop, _store.GetLoop(_id));
        }
    }

    [Fact]
    public void ChangingClockTokensInFixedModeNeverChangesTheSelectedCadence()
    {
        var run = Begin(76);
        for (int i = 0; i < 2; i++)
        {
            var end = run.Loop.NextDueAt!.Value;
            run = _store.FinishLoopTick(Answer(run), "continue", "Keep checking", end);
            Assert.Equal(end.AddSeconds(76), run.Loop.NextDueAt);
            Assert.Equal(76, run.Loop.DelaySeconds);
        }
    }

    [Theory]
    [InlineData("done", LoopStatus.Done)]
    [InlineData("continue", LoopStatus.Exhausted)]
    [InlineData("blocked", LoopStatus.Paused)]
    [InlineData("needs_user", LoopStatus.Paused)]
    [InlineData("needs_external", LoopStatus.Paused)]
    [InlineData("wait", LoopStatus.Paused)]
    [InlineData("error", LoopStatus.Paused)]
    public void TheLastTickDistinguishesTheStopConditionFromExhaustionAndManualIntervention(string verdict, LoopStatus expected)
    {
        var answered = Answer(Begin(maxTicks: 1));
        Assert.Throws<ArgumentException>(() => _store.FinishLoopTick(answered, "yes", "Unknown"));
        var result = _store.FinishLoopTick(answered, verdict, "Judgment", Start);
        Assert.Equal(expected, result.Loop.Status);
        Assert.Null(result.Loop.NextDueAt);
        Assert.Equal(1, result.Loop.TicksUsed);
        Assert.Equal(expected == LoopStatus.Exhausted ? "Tick budget exhausted." : "Judgment", result.Loop.Reason);
        Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(result, Start.AddDays(1)));
        Assert.Throws<InvalidOperationException>(() => _store.BeginLoopRun(_id, result.Loop.Revision));
        var fresh = _store.SetLoop(_id, "New", null, 2, expectedRevision: result.Loop.Revision);
        Assert.Equal(0, fresh.TicksUsed);
        Assert.Null(fresh.LastFiredAt);
        Assert.Null(fresh.LastAnswerSequence);
        Assert.Equal(LoopStatus.Paused, fresh.Status);
    }

    [Fact]
    public void RestartRetainsTheChargeWithoutReplayingOrRestoringRunCredentials()
    {
        var first = Answer(Begin());
        var next = _store.FinishLoopTick(first, "continue", "Again", Start);
        var interrupted = _store.ChargeLoopTick(next, next.Loop.NextDueAt);
        _store.Dispose();
        using var reopened = new SessionStore(Database, "work");
        var saved = Assert.IsType<SessionLoop>(reopened.GetLoop(_id));
        Assert.Equal(LoopStatus.Running, saved.Status);
        Assert.Equal(2, saved.TicksUsed);
        Assert.Equal(first.Loop.LastAnswerSequence, saved.LastAnswerSequence);
        string view = JsonSerializer.Serialize(saved);
        Assert.DoesNotContain(interrupted.RunId, view);
        Assert.DoesNotContain(interrupted.TickId!, view);
        Assert.Throws<InvalidOperationException>(() => reopened.BeginLoopRun(_id, saved.Revision));
        Assert.Throws<InvalidOperationException>(() => reopened.SetLoop(_id, "Replace", null, 100, expectedRevision: saved.Revision));
        Assert.Throws<InvalidOperationException>(() => reopened.ClearLoop(_id, saved.Revision));
        var paused = reopened.PauseLoop(_id, saved.Revision, "Recovered");
        Assert.Equal(LoopStatus.Paused, paused.Status);
        Assert.Null(paused.NextDueAt);
        var resumed = reopened.BeginLoopRun(_id, paused.Revision, Start.AddDays(4));
        Assert.Equal(2, resumed.Loop.TicksUsed);
        Assert.Equal(Start.AddDays(4).AddSeconds(5), resumed.Loop.NextDueAt);
        Assert.NotEqual(interrupted.RunId, resumed.RunId);
        Assert.Throws<InvalidOperationException>(() => reopened.StopLoopRun(interrupted, "Late"));
        Assert.Equal(2, reopened.Messages(_id).Count);
    }

    [Fact]
    public void QueuedInputTakesPrecedenceWithoutBeingConsumed()
    {
        var loop = _store.SetLoop(_id, "Watch", 90, 4);
        var held = _store.EnqueueInput(_id, "Prior request", []);
        Assert.Throws<InvalidOperationException>(() => _store.BeginLoopRun(_id, loop.Revision, Start));
        _store.RemoveQueuedInput(_id, held.Id);
        var run = _store.BeginLoopRun(_id, loop.Revision, Start);
        held = _store.EnqueueInput(_id, "Before charge", []);
        Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(run, Start));
        Assert.Equal(0, _store.GetLoop(_id)!.TicksUsed);
        _store.RemoveQueuedInput(_id, held.Id);
        var answered = Answer(run);
        held = _store.EnqueueInput(_id, "During review", []);
        var state = _store.FinishLoopTick(answered, "continue", "Next", Start).Loop;
        Assert.Equal(LoopStatus.Paused, state.Status);
        Assert.Contains("queued input", state.Reason);
        Assert.Null(state.NextDueAt);
        Assert.Equal(held.Id, Assert.Single(_store.QueuedInputs(_id)).Id);
        Assert.Equal(1, state.TicksUsed);
    }

    [Fact]
    public void ANewClientCannotAdoptAnotherClientsTimerOrTick()
    {
        using var peer = new SessionStore(Database, "work");
        var prior = Answer(Begin());
        var paused = peer.PauseLoop(_id, prior.Loop.Revision);
        var run = peer.BeginLoopRun(_id, paused.Revision, Start.AddMinutes(2));
        var current = Answer(run);
        var staleOwner = prior with { Loop = current.Loop, TickId = current.TickId };
        var staleTick = current with { TickId = prior.TickId };
        foreach (var stale in new[] { staleOwner, staleTick, prior, run })
        {
            Assert.Throws<InvalidOperationException>(() => _store.FinishLoopTick(stale, "done", "Late", Start));
            Assert.Throws<InvalidOperationException>(() => _store.StopLoopRun(stale, "Late"));
            Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(stale, Start.AddDays(1)));
        }
        Assert.Equal(current.Loop, peer.GetLoop(_id));
        Assert.Equal(LoopStatus.Done, _store.FinishLoopTick(current, "done", "Verified").Loop.Status);
    }

    [Fact]
    public void ClearingAndRecreatingNeverAcceptsAnOlderRevision()
    {
        var prior = _store.SetLoop(_id, "Test", null, 3);
        Assert.Throws<InvalidOperationException>(() => _store.SetLoop(_id, "Replace", null, 3));
        _store.ClearLoop(_id, prior.Revision);
        Assert.Null(_store.GetLoop(_id));
        var current = _store.SetLoop(_id, prior.Prompt, null, prior.MaxTicks);
        Assert.True(current.Revision > prior.Revision);
        Assert.Throws<InvalidOperationException>(() => _store.BeginLoopRun(_id, prior.Revision));
        Assert.Throws<InvalidOperationException>(() => _store.PauseLoop(_id, prior.Revision));
        Assert.Throws<InvalidOperationException>(() => _store.ClearLoop(_id, prior.Revision));
        Assert.Throws<InvalidOperationException>(() => _store.SetLoop(_id, "Stale", null, 1, expectedRevision: prior.Revision));
        Assert.Equal(current, _store.GetLoop(_id));
    }

    [Fact]
    public void SimultaneousAdmissionOnlyAllowsOneKindAndEditingTheOtherDoesNotRevokeIt()
    {
        using var peer = new SessionStore(Database, "work");
        var goal = _store.SetGoal(_id, "Check output", 3);
        var timer = Begin(later: true);
        Assert.Throws<InvalidOperationException>(() => peer.BeginGoalRun(_id, goal.Revision));
        goal = peer.EditGoal(_id, goal.Revision, "Updated goal");
        goal = peer.PauseGoal(_id, goal.Revision);
        Assert.Equal(timer.Loop, _store.GetLoop(_id));
        var paused = _store.StopLoopRun(timer, "Manual pause");
        var active = peer.BeginGoalRun(_id, goal.Revision);
        Assert.Throws<InvalidOperationException>(() => _store.BeginLoopRun(_id, paused.Revision));
        var replaced = _store.SetLoop(_id, "Updated", null, 2, expectedRevision: paused.Revision);
        replaced = _store.PauseLoop(_id, replaced.Revision);
        _store.ClearLoop(_id, replaced.Revision);
        Assert.Equal(active.Goal.Revision, _store.GetGoal(_id)!.Revision);
        string other = _store.Create("Other chat").Id;
        var loop = _store.SetLoop(other, "Watch", 90, 4);
        Assert.Equal(LoopStatus.Running, _store.BeginLoopRun(other, loop.Revision).Loop.Status);
    }

    [Fact]
    public async Task CompetingGoalAndLoopStartsAndDuplicateTickClaimsHaveOnlyOneWinner()
    {
        using var peer = new SessionStore(Database, "work");
        var goal = _store.SetGoal(_id, "Check output", 3);
        var loop = _store.SetLoop(_id, "Watch", null, 4);
        static bool Try(Action action)
        {
            try { action(); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var token = TestContext.Current.CancellationToken;
        var starts = await Task.WhenAll(
            Task.Run(() => Try(() => _store.BeginGoalRun(_id, goal.Revision)), token),
            Task.Run(() => Try(() => peer.BeginLoopRun(_id, loop.Revision)), token));
        Assert.NotEqual(starts[0], starts[1]);
        if (starts[0]) peer.PauseGoal(_id, peer.GetGoal(_id)!.Revision);
        else loop = _store.PauseLoop(_id, _store.GetLoop(_id)!.Revision);
        var active = _store.BeginLoopRun(_id, loop.Revision, Start);
        var charges = await Task.WhenAll(
            Task.Run(() => Try(() => _store.ChargeLoopTick(active, Start)), token),
            Task.Run(() => Try(() => peer.ChargeLoopTick(active, Start)), token));
        Assert.NotEqual(charges[0], charges[1]);
        Assert.Equal(1, _store.GetLoop(_id)!.TicksUsed);
    }

    [Fact]
    public void NewMessagesOrHiddenSummariesInvalidateATimerAndALateDecision()
    {
        var earlier = _store.Append(_id, new("assistant", "Before"));
        var run = Begin();
        _store.Compact(_id, earlier.Sequence, new("user", "Handoff"));
        Assert.Throws<InvalidOperationException>(() => _store.ChargeLoopTick(run, Start));
        var paused = _store.StopLoopRun(run, "Review context");
        var newRun = _store.BeginLoopRun(_id, paused.Revision, Start);
        var tick = _store.ChargeLoopTick(newRun, Start);
        Assert.Throws<InvalidOperationException>(() => _store.RecordLoopAnswer(tick, earlier.Sequence));
        var foreign = _store.Append(_store.Create("Other").Id, new("assistant", "Other"));
        Assert.Throws<InvalidOperationException>(() => _store.RecordLoopAnswer(tick, foreign.Sequence));
        var question = _store.Append(_id, new("user", "Now"));
        Assert.Throws<InvalidOperationException>(() => _store.RecordLoopAnswer(tick, question.Sequence));
        var call = _store.Append(_id, new("assistant", "", [new("a", "inspect", "{}")]));
        Assert.Throws<InvalidOperationException>(() => _store.RecordLoopAnswer(tick, call.Sequence));
        var tool = _store.Append(_id, new("tool", "OK", ToolCallId: "a"));
        Assert.Throws<InvalidOperationException>(() => _store.RecordLoopAnswer(tick, tool.Sequence));
        var response = _store.Append(_id, new("assistant", "Result"));
        var answered = _store.RecordLoopAnswer(tick, response.Sequence);
        Assert.Throws<InvalidOperationException>(() => _store.RecordLoopAnswer(answered, response.Sequence));
        _store.Append(_id, new("user", "Intervening request"));
        Assert.Throws<InvalidOperationException>(() => _store.FinishLoopTick(answered, "done", "Late"));
        Assert.Equal(answered.Loop, _store.GetLoop(_id));
        var recovered = _store.StopLoopRun(answered, "Review");
        Assert.Equal(response.Sequence, recovered.LastAnswerSequence);
    }

    [Fact]
    public void BranchesImportsApiSessionsAndOtherProfilesNeverAcquireTheLoop()
    {
        var first = _store.Append(_id, new("user", "Visible question"));
        var loop = _store.SetLoop(_id, "Private loop marker", 90, 3);
        using var other = new SessionStore(Database, "other");
        Assert.Null(other.GetLoop(_id));
        Assert.Throws<KeyNotFoundException>(() => other.BeginLoopRun(_id, loop.Revision));
        Assert.Throws<KeyNotFoundException>(() => other.SetLoop(_id, "Alien", null, 1, expectedRevision: loop.Revision));
        Assert.Throws<KeyNotFoundException>(() => other.PauseLoop(_id, loop.Revision));
        Assert.Throws<KeyNotFoundException>(() => other.ClearLoop(_id, loop.Revision));
        var api = _store.Create(apiManaged: true);
        Assert.Throws<InvalidOperationException>(() => _store.SetLoop(api.Id, "Secret", 45, 1));
        Assert.Null(_store.GetLoop(api.Id));
        Assert.Null(_store.GetLoop(_store.Branch(_id).Id));
        Assert.Null(_store.GetLoop(_store.BranchBefore(_id, first.Sequence).Id));
        string json = _store.ExportJson(_id);
        Assert.DoesNotContain(loop.Prompt, json);
        Assert.Null(_store.GetLoop(_store.ImportJson(json).Id));
        _store.Archive(_id, true);
        Assert.Throws<InvalidOperationException>(() => _store.BeginLoopRun(_id, loop.Revision));
        Assert.Throws<InvalidOperationException>(() => _store.ClearLoop(_id, loop.Revision));
        _store.Archive(_id, false);
        _store.Delete(_id);
        Assert.Null(_store.GetLoop(_id));
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM session_loops";
        Assert.Equal(0L, cmd.ExecuteScalar());
    }

    [Fact]
    public void BoundsAreCheckedBeforeThePreviousScheduleIsReplaced()
    {
        var valid = _store.SetLoop(_id, new string('a', 4000), 86400, 100, until: new string('b', 4000));
        foreach (int seconds in new[] { -1, 0, 29, 86401 })
            Assert.Throws<ArgumentOutOfRangeException>(() => _store.SetLoop(_id, "Task", seconds, 1, expectedRevision: valid.Revision));
        foreach (int count in new[] { -1, 0, 101 })
            Assert.Throws<ArgumentOutOfRangeException>(() => _store.SetLoop(_id, "Task", 30, count, expectedRevision: valid.Revision));
        foreach (string invalid in new[] { "", " \r\n", "a\0b", "\u202eInvisible", new string('a', 4001) })
        {
            Assert.ThrowsAny<ArgumentException>(() => _store.SetLoop(_id, invalid, 30, 1, expectedRevision: valid.Revision));
            Assert.ThrowsAny<ArgumentException>(() => _store.SetLoop(_id, "Task", 30, 1, until: invalid, expectedRevision: valid.Revision));
        }
        Assert.Equal(valid, _store.GetLoop(_id));
    }
}
