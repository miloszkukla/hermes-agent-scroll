using Hermes.Context;
using Microsoft.Data.Sqlite;

namespace Hermes.Routines;

/// <summary>The host is temporarily refusing new manual and timed starts.</summary>
public sealed class RoutinePausedException : InvalidOperationException
{
    public RoutinePausedException() : base("Routine starts are paused.") { }
}

/// <summary>
/// A profile-local scheduler. The host supplies the agent invocation and controls
/// the polling lifetime. Creating a scheduler never starts an agent or timer.
/// </summary>
public sealed partial class RoutineScheduler
{
    private const int MaxParallelRuns = 4;
    private static readonly int[] FinishRetryMilliseconds = [100, 400, 1600];
    private readonly RoutineStore _store;
    private readonly Func<Routine, RoutineExecution, CancellationToken, Task<string>> _execute;
    private readonly TimeProvider _clock;
    private readonly HashSet<(string Id, DateTimeOffset Due)> _deferred = [];
    private DateTimeOffset? _unavailableSince;
    private string? _definitionError;

    public RoutineScheduler(string databasePath, Func<Routine, CancellationToken, Task<string>> execute,
        TimeProvider? clock = null) : this(databasePath, Wrap(execute), clock) { }

    private static Func<Routine, RoutineExecution, CancellationToken, Task<string>> Wrap(
        Func<Routine, CancellationToken, Task<string>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return (job, _, token) => execute(job, token);
    }

    public RoutineScheduler(string databasePath, Func<Routine, RoutineExecution, CancellationToken, Task<string>> execute,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _clock = clock ?? TimeProvider.System;
        _execute = execute;
        _store = new RoutineStore(databasePath);
        RecoverInterruptedRuns();
    }

    public string? LastTickError { get; private set; }

    /// <summary>
    /// Optional host gate for each new run. Called under the claim transaction before any
    /// schedule or ledger changes. Keep this probe quick and do not reenter the scheduler.
    /// Refusals leave timed slots due and throw RoutinePausedException for manual starts.
    /// </summary>
    public Func<bool>? CanStartRun { get; init; }

    internal bool UsesDatabase(string path) => _store.UsesDatabase(path);

    /// <summary>Default for recurring jobs without an explicit catch-up policy or grace window.</summary>
    public bool CatchUpMissed { get; set; } = true;

    public IReadOnlyList<Routine> List() => _store.Read(db => db.List());

    public Routine? Get(string id) => _store.Read(db => db.Find(id));

    public IReadOnlyList<RoutineRun> History(string id, int limit = 50)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return _store.Read(db => db.Runs(id, limit));
    }

    public Routine Create(RoutineDraft draft)
    {
        var now = _clock.GetUtcNow();
        var (definition, schedule) = Validate(draft);
        var next = FirstOccurrence(schedule, now);
        var job = new Routine(Guid.NewGuid().ToString("N"), definition, now, next);
        return _store.Write(db => db.Save(job));
    }

    private static void CheckExpected(Routine job, RoutineDraft? expected)
    {
        if (expected != null && job.Draft != expected)
            throw new InvalidOperationException("This routine changed. Review it again before continuing.");
    }

    public Routine Update(string id, RoutineDraft draft, bool repeatSpecified = false, RoutineDraft? expected = null)
    {
        return _store.Write(db =>
        {
            var job = db.Get(id);
            CheckExpected(job, expected);
            if (job.Running)
                throw new InvalidOperationException("Stop the active run before editing the routine.");

            var (definition, schedule) = Validate(draft, job.Draft);
            // Editing a prompt must not move an existing relative reminder.
            var changed = job.Schedule != definition.Schedule || job.TimeZone != definition.TimeZone;
            if (changed)
            {
                // A one-shot's automatic limit is not an explicit recurring limit.
                if (!schedule.Once && !repeatSpecified && definition.Repeat == 1 &&
                    job.Draft.Repeat == 1 && job.IsOneShot)
                    definition = definition with { Repeat = null };
                job = job with
                {
                    NextRunAt = FirstOccurrence(schedule, _clock.GetUtcNow()),
                    RunCount = schedule.Once ? 0 : job.RunCount
                };
            }
            else if (job.Paused && !definition.Paused)
                CheckResume(job, schedule);
            if (definition.Repeat <= job.RunCount && job.NextRunAt is not null)
                throw new ArgumentException("Repeat must exceed the number of scheduled runs already made.");

            return db.Save(job with { Draft = definition });
        });
    }

    public Routine Pause(string id, RoutineDraft? expected = null) => _store.Write(db =>
    {
        var job = db.Get(id);
        CheckExpected(job, expected);
        if (job.NextRunAt is null)
            throw new InvalidOperationException("This routine has no scheduled runs left.");
        return db.Save(job with { Draft = job.Draft with { Paused = true } });
    });

    public Routine Resume(string id, RoutineDraft? expected = null) => _store.Write(db =>
    {
        var job = db.Get(id);
        CheckExpected(job, expected);
        CheckResume(job, Parse(job.Draft));
        // Preserve an overdue slot. The next tick records its catch-up or skip decision.
        return db.Save(job with { Draft = job.Draft with { Paused = false } });
    });

    /// <summary>Schedule a fresh one-shot occurrence without discarding earlier run history.</summary>
    public Routine Rearm(string id, string schedule, RoutineDraft? expected = null) => _store.Write(db =>
    {
        var job = db.Get(id);
        CheckExpected(job, expected);
        if (job.Running)
            throw new InvalidOperationException("Stop the active run before rearming the routine.");
        var (draft, replacement) = Validate(job.Draft with { Schedule = schedule, Paused = false });
        if (!Parse(job.Draft).Once || !replacement.Once)
            throw new ArgumentException("Only a one-shot can be rearmed with a new one-shot time.");
        return db.Save(job with
        {
            Draft = draft,
            NextRunAt = FirstOccurrence(replacement, _clock.GetUtcNow()),
            RunCount = 0
        });
    });

    public bool Delete(string id, RoutineDraft? expected = null) => _store.Write(db =>
    {
        if (db.Find(id) is not { } job) return false;
        CheckExpected(job, expected);
        if (job.Running)
            throw new InvalidOperationException("Stop the active run before removing this routine.");
        return db.Delete(id);
    });

    /// <summary>Requests cancellation of the current attempt, including one running in another process.</summary>
    public bool Cancel(string id, RoutineDraft? expected = null) => _store.Write(db =>
    {
        if (expected != null) CheckExpected(db.Get(id), expected);
        return db.RequestCancel(id);
    });

    public async Task<RoutineRun> RunNowAsync(string id, CancellationToken cancellationToken = default,
        string? extraPrompt = null, RoutineDraft? expected = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RecoverInterruptedRuns();
        return await TryRunAsync(id, true, cancellationToken, extraPrompt, expected).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The routine is already running, paused or complete.");
    }

    /// <summary>Claims due jobs and awaits their callbacks. Each occurrence has at most one owner.</summary>
    public async Task<int> TickAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var processed = await TickCoreAsync(cancellationToken).ConfigureAwait(false);
            LastTickError = _definitionError;
            return processed;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            RecordStoreFailure(ex);
            throw;
        }
    }

    private async Task<int> TickCoreAsync(CancellationToken cancellationToken)
    {
        var due = DueJobs();
        var count = 0;
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxParallelRuns };
        await Parallel.ForEachAsync(due, options, async (id, ct) =>
        {
            if (await TryRunAsync(id, false, ct).ConfigureAwait(false) is not null)
                Interlocked.Increment(ref count);
        }).ConfigureAwait(false);
        return count;
    }

    /// <summary>Run until the host shuts down. Transient store failures are visible and retried.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        List<Task> running = [];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    // Reap finished attempts without waiting for a long model turn.
                    // New jobs can become due while earlier attempts are still running.
                    foreach (var task in running.Where(task => task.IsCompleted).ToArray())
                    {
                        running.Remove(task);
                        await task.ConfigureAwait(false);
                    }
                    if (running.Count < MaxParallelRuns)
                    {
                        var due = DueJobs();
                        foreach (var id in due.Take(MaxParallelRuns - running.Count))
                            running.Add(Task.Run(() => TryRunAsync(id, false, lifetime.Token), lifetime.Token));
                    }
                    LastTickError = _definitionError;
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    RecordStoreFailure(ex);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), _clock, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host owns the lifetime of the loop.
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }
    }

    private RoutineSchedule Parse(RoutineDraft draft) => RoutineSchedule.Parse(draft.Schedule, draft.TimeZone, _clock.LocalTimeZone);

    private IEnumerable<string> DueJobs()
    {
        RecoverInterruptedRuns();
        var now = _clock.GetUtcNow();
        var (due, unreadable) = _store.Read(db => db.Due(now));
        _definitionError = unreadable == 0 ? null : "A stored routine definition could not be read. Review the routine database.";
        lock (_deferred)
        {
            // A one-shot due during an observed store outage gets one chance on
            // recovery. Track exact slots, including those waiting for capacity.
            if (_deferred.Count > 0)
                _deferred.IntersectWith(due.Select(job => (job.Id, job.NextRunAt!.Value)));
            if (_unavailableSince is { } since)
            {
                foreach (var job in due)
                {
                    if (job.NextRunAt is { } slot && since - slot <= TimeSpan.FromMinutes(2))
                        _deferred.Add((job.Id, slot));
                }
                _unavailableSince = null;
            }
        }
        // Filter delayed starts before taking the parallelism limit. Other jobs
        // with the same due time should be able to start immediately.
        return due.Where(job => !WaitingForJitter(job, now)).Select(job => job.Id);
    }

    private bool WaitingForJitter(Routine job, DateTimeOffset now)
    {
        if (job.Draft.JitterSeconds is not > 0) return false;
        try { return Parse(job.Draft).Holds(job, job.NextRunAt!.Value, now); }
        catch (Exception ex) when (ex is ArgumentException or InvalidTimeZoneException)
        {
            return false; // Claim rechecks the schedule under the write lock and pauses it if still invalid.
        }
    }

    private void RecordStoreFailure(Exception error)
    {
        lock (_deferred)
            _unavailableSince ??= _clock.GetUtcNow();
        LastTickError = ErrorText(error);
    }

    private bool Deferred(string id, DateTimeOffset due)
    {
        lock (_deferred)
            return _deferred.Contains((id, due));
    }

    private (RoutineDraft Draft, RoutineSchedule Schedule) Validate(RoutineDraft draft, RoutineDraft? previous = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Prompt);
        if (draft.Delivery is { } target && (string.IsNullOrEmpty(target.Alias) || target.Alias.Length > 48 ||
            !char.IsAsciiLetterOrDigit(target.Alias[0]) || target.Alias.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            target.Fingerprint is not { Length: 64 } || target.Fingerprint.Any(c => !char.IsAsciiHexDigitLower(c))))
            throw new ArgumentException("Choose a valid, configured report destination.");
        var schedule = Parse(draft);
        if (!schedule.IsCron && previous is not null && previous.Schedule != draft.Schedule)
        {
            // Drop inherited cron settings when moving to an interval or one-shot.
            if (draft.GraceMinutes == previous.GraceMinutes)
                draft = draft with { GraceMinutes = null };
            if (draft.JitterSeconds == previous.JitterSeconds)
                draft = draft with { JitterSeconds = null };
        }
        if (draft.GraceMinutes is < 0 or > 1440)
            throw new ArgumentException("Grace must be between 0 and 1440 minutes.");
        if (draft.GraceMinutes.HasValue && !schedule.IsCron)
            throw new ArgumentException("Only a cron schedule can specify a grace window.");
        if (draft.JitterSeconds is < 0 or > 3600)
            throw new ArgumentException("Jitter must be between 0 and 3600 seconds.");
        if (draft.JitterSeconds > 0 && !schedule.IsCron)
            throw new ArgumentException("Only a cron schedule can specify jitter.");

        var prompt = draft.Prompt.Trim();
        var name = string.IsNullOrWhiteSpace(draft.Name) ? prompt[..Math.Min(prompt.Length, 50)] : draft.Name.Trim();
        var workspace = string.IsNullOrWhiteSpace(draft.Workspace) ? null : draft.Workspace.Trim();
        if (workspace is not null && (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace)))
            throw new ArgumentException("Select an existing, absolute workspace directory.");

        return (draft with
        {
            Name = name,
            Prompt = prompt,
            Schedule = draft.Schedule.Trim(),
            TimeZone = string.IsNullOrWhiteSpace(draft.TimeZone) ? null : draft.TimeZone.Trim(),
            Workspace = workspace,
            JitterSeconds = draft.JitterSeconds > 0 ? draft.JitterSeconds : null,
            Repeat = schedule.Once ? 1 : draft.Repeat > 0 ? draft.Repeat : null
        }, schedule);
    }

    private static DateTimeOffset FirstOccurrence(RoutineSchedule schedule, DateTimeOffset now)
    {
        var next = schedule.Next(now);
        if (next < now.AddMinutes(-2))
            throw new ArgumentException("This one-shot time is in the past. Choose a future time.");
        return next;
    }

    private void CheckResume(Routine job, RoutineSchedule schedule)
    {
        if (job.NextRunAt is null || schedule.Once && job.NextRunAt < _clock.GetUtcNow().AddMinutes(-2))
            throw new InvalidOperationException("This routine has expired. Edit its schedule to set a new run time.");
    }

    private async Task<RoutineRun?> TryRunAsync(string id, bool manual, CancellationToken cancellationToken,
        string? extraPrompt = null, RoutineDraft? expected = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runId = Guid.NewGuid().ToString("N");
        using var lease = _store.Lease(runId);
        var claim = _store.Write(db =>
        {
            // A request may have waited for a concurrent claim. Check admission here,
            // including before missed occurrences can be counted or a slot consumed.
            cancellationToken.ThrowIfCancellationRequested();
            var admitted = CanStartRun?.Invoke() ?? true;
            cancellationToken.ThrowIfCancellationRequested();
            if (!admitted)
            {
                if (manual) throw new RoutinePausedException();
                return null;
            }
            return Claim(db, id, runId, manual, expected);
        });
        if (claim is null)
            return null;

        var (job, run) = claim.Value;
        using var stopWatching = new CancellationTokenSource();
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watcher = WatchCancellationAsync(runId, execution, stopWatching.Token);
        try
        {
            execution.Token.ThrowIfCancellationRequested();
            if (job.Workspace is not null && !Directory.Exists(job.Workspace))
                throw new DirectoryNotFoundException("The routine's workspace is unavailable.");
            // Only the callback sees this copy. The persisted job remains unchanged.
            if (!string.IsNullOrWhiteSpace(extraPrompt))
            {
                var prompt = $"{job.Prompt}\n\nAdditional context for this run only\n\n{extraPrompt.Trim()}";
                job = job with { Draft = job.Draft with { Prompt = prompt } };
            }
            var output = await _execute(job, new RoutineExecution(_store, runId), execution.Token).ConfigureAwait(false);
            execution.Token.ThrowIfCancellationRequested();
            run = run with { Status = RoutineRunStatus.Succeeded, Output = SecretRedactor.Redact(output) };
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested)
        {
            bool interrupted = cancellationToken.IsCancellationRequested && !manual;
            run = run with
            {
                Status = interrupted ? RoutineRunStatus.Interrupted : RoutineRunStatus.Cancelled,
                Error = interrupted ? "Scheduler stopped during this run. Review before resuming." : "Cancelled by user."
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            run = run with { Status = RoutineRunStatus.Failed, Error = ErrorText(ex) };
        }
        finally
        {
            await stopWatching.CancelAsync().ConfigureAwait(false);
            await watcher.ConfigureAwait(false);
        }

        run = run with { FinishedAt = _clock.GetUtcNow() };
        // Keep the original lease through transient storage failures. Only retry
        // the transaction, never the callback or any delivery it performed.
        for (int attempt = 0; ; attempt++)
        {
            try { return _store.Write(db => Finish(db, run)); }
            catch (Exception ex) when (attempt < FinishRetryMilliseconds.Length &&
                ex is IOException or SqliteException { SqliteErrorCode: 5 or 6 or 10 or 14 })
            {
                var delay = TimeSpan.FromMilliseconds(FinishRetryMilliseconds[attempt]);
                await Task.Delay(delay, _clock, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task WatchCancellationAsync(string runId, CancellationTokenSource execution, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                try
                {
                    if (_store.Read(db => db.CancellationRequested(runId)))
                    {
                        await execution.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    // A temporarily busy database must not discard a completed callback.
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    // The slot and the running ledger row are committed together before calling the host.
    private (Routine, RoutineRun)? Claim(RoutineStore.Session db, string id, string runId, bool manual, RoutineDraft? expected)
    {
        var job = db.Find(id);
        var now = _clock.GetUtcNow();
        if (job is null || job.Paused || job.Running || job.NextRunAt is not { } due || !manual && due > now)
            return null;
        CheckExpected(job, expected);
        if (job.Draft.Repeat is > 0 && job.RunCount >= job.Draft.Repeat)
        {
            // A stale next_at on a fully spent job must never dispatch it again.
            db.Save(job with { NextRunAt = null });
            return null;
        }

        var extra = manual && due > now;
        RoutineSchedule schedule;
        DateTimeOffset? next;
        int slots;
        try
        {
            schedule = Parse(job.Draft);
            if (!manual && schedule.Holds(job, due, now))
                return null;
            next = extra ? due : schedule.Once ? null : schedule.Next(now);
            slots = !manual && now - due > schedule.Grace(due, job.Draft.GraceMinutes) &&
                !(schedule.Once && Deferred(id, due)) ? schedule.CountMissed(due, now) : 0;
        }
        catch (Exception ex) when (!manual && ex is ArgumentException or InvalidTimeZoneException)
        {
            // A schedule can become unreadable after a move to a system with
            // different time zones. Keep its slot and repeat budget for repair.
            var invalid = new RoutineRun(runId, id, due, now, null, RoutineRunStatus.Running, false)
                { RoutineName = RoutineInbox.Label(job.Name) };
            db.Add(invalid);
            db.Finish(invalid with
            {
                FinishedAt = now, Status = RoutineRunStatus.Failed,
                Error = "This schedule or time zone is unavailable. Edit the routine before resuming."
            });
            db.Save(job with { Draft = job.Draft with { Paused = true } });
            return null;
        }
        if (slots > 0)
        {
            bool catchUp = job.Draft.CatchUp ?? (!schedule.Once && job.Draft.GraceMinutes is null && CatchUpMissed);
            var missed = slots - (catchUp ? 1 : 0);
            if (missed > 0)
            {
                var reason = catchUp ? "Missed occurrences combined into one catch-up." : "Past the catch-up window.";
                if (slots == RoutineSchedule.MaxCountedSlots)
                    reason += $" Counting stopped at {slots} occurrences.";
                db.Add(new RoutineRun(Guid.NewGuid().ToString("N"), id, due, now, now, RoutineRunStatus.Missed,
                    false, Error: reason, MissedCount: missed) { RoutineName = RoutineInbox.Label(job.Name) });
            }
            if (!catchUp)
            {
                db.Save(job with { NextRunAt = next });
                return null;
            }
        }

        var count = job.RunCount + (extra ? 0 : 1);
        var run = new RoutineRun(runId, id, extra ? null : due, now, null, RoutineRunStatus.Running, manual)
            { RoutineName = RoutineInbox.Label(job.Name) };
        var claimed = db.Save(job with
        {
            RunCount = count, NextRunAt = job.Draft.Repeat > 0 && count >= job.Draft.Repeat ? null : next,
            LastStatus = run.Status, LastRunAt = now, LastError = null
        });
        db.Add(run);
        return (claimed, run);
    }

    private RoutineRun Finish(RoutineStore.Session db, RoutineRun run)
    {
        // A callback can return before the next cancellation poll. Check the
        // durable request under the same write lock that finalizes this run.
        if (db.CancellationRequested(run.Id))
            run = run with { Status = RoutineRunStatus.Cancelled, Output = null, Error = "Cancelled by user." };
        run = db.Finish(run) ?? throw new InvalidOperationException("Run ownership changed before completion.");
        var job = db.Get(run.RoutineId);
        if (run.Status == RoutineRunStatus.Interrupted)
        {
            db.Save(job with { Draft = job.Draft with { Paused = true } });
        }
        else if (job.NextRunAt is { } next && run.FinishedAt is { } finished &&
                 (run.ScheduledAt.HasValue || next <= finished))
        {
            // An early manual fire leaves the scheduled slot and repeat count intact.
            var schedule = Parse(job.Draft);
            db.Save(job with { NextRunAt = schedule.Once ? finished : schedule.Next(finished) });
        }
        return run;
    }

    private void RecoverInterruptedRuns()
    {
        foreach (var run in _store.Read(db => db.Runs()))
        {
            FileStream lease;
            try
            {
                lease = _store.Lease(run.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // Another desktop or CLI instance still owns this run.
            }
            using (lease)
            {
                _store.Write(db =>
                {
                    var cancelled = db.CancellationRequested(run.Id);
                    var interrupted = run with
                    {
                        Status = cancelled ? RoutineRunStatus.Cancelled : RoutineRunStatus.Interrupted,
                        FinishedAt = _clock.GetUtcNow(),
                        Error = cancelled ? "Cancelled by user." :
                            "Run owner exited before saving the outcome. Review the attempt before retrying."
                    };
                    if (db.Finish(interrupted) == null)
                        return false;
                    // A manual test fire never consumes or cancels a future occurrence.
                    if (!cancelled && run.ScheduledAt.HasValue)
                    {
                        var job = db.Get(run.RoutineId);
                        db.Save(job with { Draft = job.Draft with { Paused = true } });
                    }
                    return true;
                });
            }
        }
    }

    private static string ErrorText(Exception error)
    {
        var message = SecretRedactor.Redact(error.Message);
        return message[..Math.Min(message.Length, 2000)];
    }
}
