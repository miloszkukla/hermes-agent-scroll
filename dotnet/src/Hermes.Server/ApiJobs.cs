using Hermes.Application;
using Hermes.Core;
using Hermes.Routines;

namespace Hermes.Server;

/// <summary>HTTP jobs share the scheduler engine, but never the personal routine database or tool permissions.</summary>
internal sealed class ApiJobs
{
    internal RoutineScheduler Scheduler { get; }
    private readonly TurnService _turns;

    internal ApiJobs(AgentHost host, TurnService turns)
    {
        _turns = turns;
        Scheduler = new RoutineScheduler(Path.Combine(host.Profile.Home, "api-routines.db"), async (job, execution, token) =>
        {
            var request = new TurnInput(TurnKind.Session, null, null, null, null, [],
                new ChatMessage("user", job.Prompt), false, false, null);
            var result = await turns.RunScheduledAsync(request, job.Name, execution, token);
            token.ThrowIfCancellationRequested();
            return result.Status == "completed" ? result.Text :
                throw new InvalidOperationException(result.Error ?? "The scheduled turn failed.");
        }) { CatchUpMissed = host.Settings.CatchUpMissed, CanStartRun = () => !host.Pause.IsPaused };
    }

    internal void Map(WebApplication app)
    {
        app.MapGet("/api/jobs", context =>
        {
            bool all = context.Flag("include_disabled");
            var jobs = Scheduler.List().Where(j => all || (!j.Completed && !j.Paused)).Select(Project);
            return context.Response.WriteAsJsonAsync(new { jobs });
        });
        app.MapPost("/api/jobs", async context =>
        {
            var body = await context.BodyAsync();
            var job = Scheduler.Create(Draft(body));
            await SendAsync(context, job);
        });
        app.MapGet("/api/jobs/{id}", context => SendAsync(context, Get(context)));
        app.MapPatch("/api/jobs/{id}", async context =>
        {
            var current = Get(context);
            var body = await context.BodyAsync();
            await SendAsync(context, Scheduler.Update(current.Id, Draft(body, current.Draft),
                repeatSpecified: body.Field("repeat").ValueKind != JsonValueKind.Undefined, expected: current.Draft));
        });
        app.MapDelete("/api/jobs/{id}", context =>
        {
            if (!Scheduler.Delete(context.Route())) throw ApiError.Missing("Job");
            return context.Response.WriteAsJsonAsync(new { ok = true });
        });
        app.MapPost("/api/jobs/{id}/pause", context => SendAsync(context, Scheduler.Pause(context.Route())));
        app.MapPost("/api/jobs/{id}/resume", async context =>
        {
            var body = await context.BodyAsync(optional: true);
            body.AllowOnly("schedule");
            var job = body.String("schedule") is { } time
                ? Scheduler.Rearm(context.Route(), time) : Scheduler.Resume(context.Route());
            await SendAsync(context, job);
        });
        app.MapPost("/api/jobs/{id}/cancel", context =>
        {
            var job = Get(context);
            return context.Response.WriteAsJsonAsync(new { ok = Scheduler.Cancel(job.Id) });
        });
        app.MapPost("/api/jobs/{id}/run", async context =>
        {
            var job = Get(context);
            var body = await context.BodyAsync(optional: true);
            body.AllowOnly("prompt");
            var attempt = await Scheduler.RunNowAsync(job.Id, context.RequestAborted, body.String("prompt", 5000), job.Draft);
            await context.Response.WriteAsJsonAsync(new { job = Project(Get(context)), run = Result(attempt) });
        });
        app.MapGet("/api/jobs/{id}/history", context =>
        {
            var job = Get(context);
            int limit = context.Number("limit", 50, 1, 200);
            return context.Response.WriteAsJsonAsync(new { runs = Scheduler.History(job.Id, limit).Select(Result) });
        });
    }

    private Routine Get(HttpContext context) => Scheduler.Get(context.Route()) ?? throw ApiError.Missing("Job");
    private static Task SendAsync(HttpContext context, Routine job) =>
        context.Response.WriteAsJsonAsync(new { job = Project(job) });

    private static RoutineDraft Draft(JsonElement body, RoutineDraft? previous = null)
    {
        body.AllowOnly("name", "prompt", "schedule", "timezone", "paused", "enabled", "repeat", "catch_up",
            "grace_minutes", "jitter_seconds", "deliver");
        if (body.String("deliver") is not (null or "local"))
            throw new ApiError("Only local delivery is supported.");
        if (body.Integer("repeat") is < 1)
            throw new ApiError("Repeat must be a positive integer.");
        string? name = body.String("name", 200) ?? previous?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new ApiError("Missing job name.");
        bool? paused = body.Boolean("paused");
        bool? enabled = body.Boolean("enabled");
        if (paused.HasValue && paused == enabled) throw new ApiError("Conflicting paused and enabled fields.");
        return new(
            name,
            body.String("prompt", 5000) ?? previous?.Prompt ?? throw new ApiError("Missing job prompt."),
            body.String("schedule") ?? previous?.Schedule ?? throw new ApiError("Missing schedule."),
            body.Field("timezone").ValueKind == JsonValueKind.Undefined ? previous?.TimeZone : body.String("timezone"),
            paused ?? !enabled ?? previous?.Paused ?? false,
            body.Field("repeat").ValueKind == JsonValueKind.Null ? null : body.Integer("repeat") ?? previous?.Repeat,
            body.Field("catch_up").ValueKind == JsonValueKind.Undefined ? previous?.CatchUp : body.Boolean("catch_up"),
            body.Field("grace_minutes").ValueKind == JsonValueKind.Undefined ? previous?.GraceMinutes : body.Integer("grace_minutes"),
            JitterSeconds: body.Field("jitter_seconds").ValueKind == JsonValueKind.Undefined
                ? previous?.JitterSeconds : body.Integer("jitter_seconds"));
    }

    private static object Project(Routine job) => new
    {
        job.Id, job.Name, job.Prompt, job.Schedule, schedule_display = job.Schedule, timezone = job.TimeZone,
        enabled = !job.Paused && !job.Completed, job.Paused, job.Draft.Repeat, catch_up = job.Draft.CatchUp,
        grace_minutes = job.Draft.GraceMinutes, jitter_seconds = job.Draft.JitterSeconds, deliver = "local",
        state = job.Running ? "running" : job.Paused ? "paused" : job.Completed ? "completed" : "scheduled",
        created_at = job.CreatedAt, next_run_at = job.NextRunAt, last_run_at = job.LastRunAt,
        last_status = job.LastStatus?.ToString().ToLowerInvariant(), run_count = job.RunCount
    };

    private object Result(RoutineRun run) => new
    {
        run.Id, job_id = run.RoutineId, status = run.Status.ToString().ToLowerInvariant(),
        started_at = run.StartedAt, finished_at = run.FinishedAt, scheduled_at = run.ScheduledAt,
        run.Manual, run.Output, run.Error, missed_count = run.MissedCount, session_id = _turns.JobSession(run)
    };
}
