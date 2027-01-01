using System.Text;
using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private void ValidateGatewayActivity()
    {
        foreach (var key in _args.Keys)
        {
            if (key is "home" or "profile" or "json" or "format" or "quiet" or "verbose" or "origin" or "port" or
                "remote" or "ssh" or "remote-hermes" or "executable" or "gateway-profile" or "start" or "recover")
                continue;
            if (key == "limit" && _args.Action == "inbox")
                continue;
            throw new ArgumentException($"Unsupported gateway {_args.Action} option --{key}.");
        }
        if (_args.Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Use text or JSON for gateway reports.");
        if (_args.Action == "inbox")
        {
            if (_args.At(2) != null || _args.Number("limit") is < 1 or > 200)
                throw new ArgumentException("Use gateway inbox [--limit N] with a limit from 1 to 200.");
        }
        else if (_args.Action is "agents" or "tasks")
        {
            if (!TerminalText.ValidId(_args.At(2)))
                throw new ArgumentException("Use gateway agents SESSION_ID [status|watch|tail ID|transcript ID|steer ID TEXT|stop ID].");
            if (GatewayWorkerCommand().Verb == WorkerVerb.Watch && _args.Json)
                throw new ArgumentException("Use gateway agents SESSION_ID --json for one snapshot, or watch for text updates.");
        }
        else if (_args.At(2) is not { Length: <= 256 } id || string.IsNullOrWhiteSpace(id) ||
            id.Any(char.IsControl) || _args.At(3) != null)
            throw new ArgumentException($"Use gateway {_args.Action} SESSION_ID.");

        foreach (string key in new[] { "executable", "gateway-profile" })
            if (_args.Get(key) is { } value && string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"--{key} needs a nonempty value.");
        if (!_args.Has("ssh") && (_args.Has("gateway-profile") || _args.Has("start") || _args.Has("recover")) &&
            (_args.Has("origin") || _args.Has("port") || string.IsNullOrWhiteSpace(_args.Get("executable") ?? _host.Settings.GatewayExecutable)))
            throw new ArgumentException("The native server selects its profile at startup. Choose its --origin or --port.");
    }

    private async Task<int> GatewayActivityAsync(GatewayClient client, CancellationToken token)
    {
        if (_args.Action == "inbox")
        {
            var inbox = await client.ListInboxAsync(_args.Number("limit") ?? 50, token);
            if (_args.Json)
                return Print(inbox, "");
            var text = new StringBuilder($"{inbox.UnreadCount} unread");
            if (inbox.Items.Count == 0)
                text.AppendLine().Append("No scheduled deliveries.");
            foreach (var item in inbox.Items)
            {
                text.AppendLine().Append(item.Unread ? "unread" : "read").Append($"  {item.DeliveredAt:u}  ")
                    .Append(GatewayLine(item.JobName)).Append(item.Running ? " (running)" : "");
                text.AppendLine().Append("  ").Append(item.SessionId).Append("  ").Append(GatewayLine(item.Preview));
            }
            return Print(inbox, text.ToString());
        }

        string sessionId = _args.At(2)!;
        if (_args.Action is "read" or "unread")
        {
            bool unread = await client.SetInboxReadAsync(sessionId, _args.Action == "read", token);
            return Print(new { sessionId, unread }, $"Marked {sessionId} as {(unread ? "unread" : "read")}.");
        }

        var session = await client.ResumeSummaryAsync(sessionId, token);
        if (_args.Action is "agents" or "tasks")
            return await GatewayWorkersAsync(client, sessionId, GatewayWorkerCommand(), token);
        if (_args.Action == "controls")
            return await GatewayControlsAsync(client, sessionId, token);
        var plan = session.TodoState;
        return Print(new { sessionId, running = session.IsRunning, revision = plan?.Revision ?? 0, todos = plan?.Todos ?? [] },
            _args.Json ? "" : RenderGatewayPlan(plan));
    }

    private async Task<int> GatewayControlsAsync(GatewayClient client, string id, CancellationToken token)
    {
        GatewayControlSnapshot state;
        try { state = await client.ReadControlAsync(id, token); }
        catch (GatewayRpcException ex) when (ex.Code == -32601)
        {
            throw new InvalidOperationException("This gateway does not support session controls.");
        }
        if (_args.Json) return Print(state, "");
        var lines = new List<string>();
        if (state.Goal is { } goal)
        {
            lines.Add($"Goal · {goal.DisplayStatus} · {goal.TurnsUsed}/{goal.MaxTurns} turns");
            lines.Add(GatewayLine(goal.Title));
            lines.AddRange(goal.Subgoals.Select((item, index) => $"{index + 1}. {GatewayLine(item)}"));
            if ((goal.WaitBarrier?.Reason ?? goal.PausedReason ?? goal.LastReason) is { Length: > 0 } reason)
                lines.Add(GatewayLine(reason));
        }
        if (state.Loop is { } loop)
        {
            lines.Add($"Loop · {loop.DisplayStatus} · {loop.Cadence} · {loop.TicksFired} ticks");
            lines.Add(GatewayLine(loop.Prompt));
            if (loop.Until.Length > 0) lines.Add("Until  " + GatewayLine(loop.Until));
        }
        if (state.Heartbeat is { } heartbeat)
        {
            lines.Add($"Heartbeat · {heartbeat.DisplayStatus} · {heartbeat.Cadence} · {heartbeat.FireCount} checks");
            lines.Add(GatewayLine(heartbeat.Prompt));
        }
        return Print(state, lines.Count == 0 ? "No goal, loop or heartbeat in this chat." : string.Join('\n', lines));
    }

    private static string RenderGatewayPlan(GatewayTodoState? plan)
    {
        if (plan == null)
            return "This session has no available plan.";
        if (plan.Todos.Count == 0)
            return $"Plan cleared at revision {plan.Revision}.";
        var text = new StringBuilder($"Plan · revision {plan.Revision}");
        foreach (var task in plan.Todos)
        {
            text.AppendLine().Append($"[{task.Status}] {task.Id}");
            if (task.Parent != null)
                text.Append($" (parent {task.Parent})");
            text.Append("  ").Append(GatewayLine(task.Content));
        }
        return text.ToString();
    }

    private static string GatewayLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}
