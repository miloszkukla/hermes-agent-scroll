using Hermes.Context;
using Hermes.Routines;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static string RoutineLabel(Routine routine)
    {
        string state = routine.Paused ? "paused" : routine.Running ? "running" : routine.Completed ? "done" :
            routine.NextRunAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? "pending";
        string target = routine.Draft.Delivery is { } report ? $"  →  {report.Alias}" : "";
        return $"{routine.Id}  {state,-16}  {routine.Schedule}  {routine.Name}{target}";
    }

    private static object RoutineOverview(Routine r) => new
    {
        r.Id, r.Name, r.Schedule, r.TimeZone, r.Workspace, r.Paused, r.Running, r.Completed, r.NextRunAt,
        r.LastStatus, r.LastRunAt, r.RunCount, r.Draft.Repeat, r.Draft.CatchUp, r.Draft.GraceMinutes, r.Draft.JitterSeconds,
        delivery = r.Draft.Delivery?.Alias
    };

    private int ShowRoutines()
    {
        var items = _host.Routines.List();
        return Print(items.Select(RoutineOverview), string.Join('\n', items.Select(RoutineLabel)));
    }

    private RoutineDraft Draft(RoutineDraft? existing = null)
    {
        string? name = _args.Get("name") ?? existing?.Name ?? _args.At(2);
        string? schedule = _args.Get("schedule") ?? existing?.Schedule ?? _args.At(3);
        string? prompt = _args.Get("prompt") ?? existing?.Prompt ?? _args.Join(4);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(schedule) || string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Supply --name NAME --schedule EXPRESSION --prompt PROMPT.");
        var target = _args.Has("local-only") ? null : existing?.Delivery;
        if (_args.Get("deliver") is { } alias)
        {
            if (_args.Has("local-only")) throw new ArgumentException("Choose --deliver ALIAS or --local-only.");
            var destination = _host.Reports.Resolve(_host.Profile.Name, alias);
            target = new(destination.Alias, destination.Fingerprint);
        }
        return new(name, prompt, schedule,
            _args.Get("zone") ?? existing?.TimeZone,
            _args.Has("paused") || existing?.Paused == true,
            _args.Has("repeat") ? RoutineSchedule.ParseRepeat(_args.Get("repeat")) : existing?.Repeat,
            _args.Has("catch-up") ? true : _args.Has("skip-missed") ? false : existing?.CatchUp,
            _args.Number("grace") ?? existing?.GraceMinutes,
            _args.Get("workspace") is { } path ? Workspace(path) : existing?.Workspace,
            _args.Number("jitter-seconds") ?? existing?.JitterSeconds, target);
    }

    private Task<bool> ConfirmDeliveryAsync(RoutineDraft draft, CancellationToken token)
    {
        if (draft.Delivery == null) return Task.FromResult(true);
        var address = _host.ResolveReport(draft.Delivery);
        string access = draft.Workspace == null ? "" : $" The report may include files from {draft.Workspace}.";
        return ConfirmAsync($"Send output of {draft.Name} to {address.Alias} ({address.Platform} · {address.Address}) on each run?{access}", token);
    }

    private async Task<int> RoutinesAsync(CancellationToken token)
    {
        var routines = _host.Routines;
        if (_args.Has("run-now") && _args.Action != "resume")
            throw new ArgumentException("Use --run-now with routines resume ID.");
        if ((_args.Has("deliver") || _args.Has("local-only")) && _args.Action is not ("add" or "create" or "edit" or "update"))
            throw new ArgumentException("Set delivery with routines create or routines update.");
        switch (_args.Action)
        {
            case "" or "list":
                return ShowRoutines();
            case "inbox" or "read" or "unread":
                return InboxCommand();
            case "destinations":
                var targets = _host.Reports.Destinations(_host.Profile.Name).Select(t => new { t.Alias, t.Platform, t.Address }).ToArray();
                return Print(targets, string.Join('\n', targets.Select(t => $"{t.Alias}  {t.Platform}  {t.Address}")));
            case "create" or "add":
                var draft = Draft();
                if (!await ConfirmDeliveryAsync(draft, token)) return 1;
                var created = routines.Create(draft);
                return Print(RoutineOverview(created), RoutineLabel(created));
            case "tick":
                int count = await routines.TickAsync(token);
                return Print(new { count }, $"Processed {count} due routines.");
            case "watch" or "start":
                await routines.RunAsync(token);
                return 0;
        }

        string id = _args.Require(2, "Supply the routine ID.");
        var item = routines.Get(id) ?? throw new KeyNotFoundException("Routine not found.");
        switch (_args.Action)
        {
            case "get" or "show":
                var prompt = SecretRedactor.Redact(item.Prompt);
                return Print(new { routine = RoutineOverview(item), prompt }, RoutineLabel(item) + "\n" + prompt);
            case "update" or "edit":
                var edited = Draft(item.Draft);
                if (!await ConfirmDeliveryAsync(edited, token)) return 1;
                item = routines.Update(id, edited, repeatSpecified: _args.Has("repeat"), expected: item.Draft);
                break;
            case "pause":
                item = routines.Pause(id, item.Draft);
                break;
            case "resume":
                string? schedule = _args.Has("run-now") ? DateTimeOffset.UtcNow.ToString("O") : _args.Get("schedule");
                if (!await ConfirmDeliveryAsync(item.Draft, token)) return 1;
                item = schedule == null ? routines.Resume(id, item.Draft) : routines.Rearm(id, schedule, item.Draft);
                break;
            case "history":
                var history = routines.History(id, _args.Number("limit") ?? 50).Select(r => new
                {
                    r.Id, r.RoutineId, r.Status, r.StartedAt, r.FinishedAt, r.MissedCount, r.Manual,
                    output = SecretRedactor.Redact(r.Output ?? r.Error ?? "")
                }).ToArray();
                return Print(history, string.Join('\n', history.Select(r => $"{r.StartedAt:u}  {r.Status}{(r.MissedCount > 0 ? $"  Missed ×{r.MissedCount}" : "")}  {r.output}")));
            case "run":
                if (!await ConfirmDeliveryAsync(item.Draft, token)) return 1;
                var run = await routines.RunNowAsync(id, token, _args.Get("prompt"), item.Draft);
                string text = SecretRedactor.Redact(run.Output ?? run.Error ?? "");
                Print(new { run.Id, run.RoutineId, run.Status, output = text }, $"{run.Status}\n{text}");
                return run.Status == RoutineRunStatus.Succeeded ? 0 : 1;
            case "cancel":
                if (!routines.Cancel(id, item.Draft))
                    throw new InvalidOperationException("This routine has no active run.");
                return Print(new { cancelled = id }, "Cancelled " + id);
            case "delete" or "remove":
                if (!await ConfirmAsync($"Delete routine {id}?", token))
                    return 1;
                if (!routines.Delete(id, item.Draft))
                    throw new InvalidOperationException("Could not delete the routine.");
                return Print(new { deleted = id }, "Deleted " + id);
            default:
                throw new ArgumentException("Unknown routine command.");
        }
        return Print(RoutineOverview(item), RoutineLabel(item));
    }
}
