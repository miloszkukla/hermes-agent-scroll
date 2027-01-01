using System.Threading.Channels;
using Hermes.Application;
using Hermes.Context;
using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private bool _gatewayWatch;
    private readonly Dictionary<string, GatewaySubagent> _reviewedWorkers = new(StringComparer.Ordinal);

    private WorkerCommand GatewayWorkerCommand() =>
        WorkerCommand.Parse(_args.At(3), _args.At(4), _args.At(5) == null ? null : _args.Join(5));

    private static string? ExactWorkerId(string? id, string[] secrets) =>
        TerminalText.ValidId(id) && id == TerminalText.Visible(id, secrets, 256) ? id : null;

    private static WorkerRow GatewayWorkerEvent(GatewaySubagentEvent update, string[] secrets)
    {
        string Text(string? value, int limit = 140) => TerminalText.Visible(value, secrets, limit);
        string status = Text(update.Status ?? update.Kind["subagent.".Length..]);
        return new(ExactWorkerId(update.SubagentId, secrets), status,
            update.Kind != "subagent.complete", false, false, Text(update.Goal), Text(update.Model),
            Text(update.ToolName), update.ToolCount, BatchId: Text(update.DelegationId, 256));
    }

    private async Task<GatewayEvent?> NextGatewayEventAsync(GatewayClient client, ConnectedQueue queue, GatewayReceipt receipt,
        ChannelReader<GatewayEvent> events, CancellationToken token)
    {
        string id = receipt.SessionId;
        if (events.TryRead(out var next)) return next;
        var readable = events.WaitToReadAsync(token).AsTask();
        while (_editor is { } editor && !readable.IsCompleted)
        {
            var pending = editor.PendingKey;
            var side = editor.Questions?.Ready;
            var ready = side == null ? await Task.WhenAny(readable, pending) :
                await Task.WhenAny(readable, pending, side);
            if (ready == readable) break;
            if (ready == side)
            {
                editor.Questions!.PublishReady();
                continue;
            }
            var key = await pending;
            if (IdleKey(key))
            {
                await editor.NextKeyAsync(token);
                diagnostics.WriteLine(IdleCommandHint);
                continue;
            }
            bool toggle = key.Key == ConsoleKey.T && key.Modifiers.HasFlag(ConsoleModifiers.Control);
            if (!toggle && key.KeyChar != '/') break; // Leave ordinary typeahead for the next composer.
            await editor.NextKeyAsync(token);
            if (toggle)
                await GatewayWorkersSlashAsync(client, id, "watch", token);
            else
            {
                var line = await editor.ReadAsync(token, "command", "/");
                if (string.IsNullOrWhiteSpace(line)) continue;
                var (verb, argument) = SplitCommand(line);
                if (WriteControlReason(line) is { } refusal) diagnostics.WriteLine(refusal);
                else if (IdleCommand(verb)) diagnostics.WriteLine(IdleCommandHint);
                else if (verb is "/agents" or "/tasks") await GatewayWorkersSlashAsync(client, id, argument, token);
                else if (BackgroundCommand.IsCommand(verb) && editor.Questions is { } jobs)
                    await GatewayJobAsync(client, jobs, id, verb, argument, token, active: true);
                else if (verb is "/plan" or "/init" or "/save" or "/diff") diagnostics.WriteLine($"Use {verb} in a private local project chat.");
                else if (verb is "/prompt" or "/compose" || IsSessionCommand(verb))
                    diagnostics.WriteLine($"Wait for this reply to finish before using {verb}.");
                else if (verb == "/btw" && editor.Questions is { } questions)
                    await SideQuestionAsync(questions, id, argument, client, active: true);
                else if (QueueCommand.IsCommand(line))
                    await GatewayQueueCommandAsync(client, queue, line, false, token, receipt);
                else diagnostics.WriteLine("Use /q, /s, /stop, /agents, /tasks, /btw, /bg or /review during a gateway turn. No command was sent.");
            }
        }
        return await readable && events.TryRead(out next) ? next : null;
    }

    private static WorkerReport GatewayWorkerReport(GatewaySubagents report, string[] secrets)
    {
        string Label(string? value, int limit = 140) => TerminalText.Visible(value, secrets, limit);
        static int? Number(int? index) => index is >= 0 and < int.MaxValue ? index + 1 : null;
        var rows = new List<WorkerRow>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var outcomes = new HashSet<(string Batch, int Index)>();
        foreach (var child in report.Subagents.OrderByDescending(row => row.CanInterrupt))
        {
            ids.Add(child.SubagentId);
            if (child.DelegationId != null && child.TaskIndex is int index)
                outcomes.Add((child.DelegationId, index));
            if (rows.Count >= WorkerLimit) continue;
            var id = ExactWorkerId(child.SubagentId, secrets);
            rows.Add(new(id, Label(child.Status), child.CanInterrupt,
                id != null && child.CanSteer, id != null && child.CanInterrupt, Label(child.Goal), Label(child.Model),
                Label(child.LastTool), child.ToolCount, Number(child.TaskIndex), Label(child.ParentId, 256),
                child.StartedAt, Label(child.DelegationId, 256), child.Depth));
        }
        int total = report.Subagents.Count;
        foreach (var item in report.Outcomes.Reverse())
        {
            if (!outcomes.Add((item.DelegationId, item.TaskIndex)) || item.SubagentId != null && !ids.Add(item.SubagentId)) continue;
            total++;
            if (rows.Count < WorkerLimit)
                rows.Add(new(ExactWorkerId(item.SubagentId, secrets), Label(item.Status), false, false, false,
                    Number: Number(item.TaskIndex), BatchId: Label(item.DelegationId, 256)));
        }
        foreach (var item in report.Delegations)
        {
            if (!outcomes.Add((item.DelegationId, item.TaskIndex))) continue;
            total++;
            if (rows.Count < WorkerLimit)
                rows.Add(new(null, Label(item.Status), false, false, false,
                    Label(item.Goal), Number: Number(item.TaskIndex), StartedAt: item.DispatchedAt,
                    BatchId: Label(item.DelegationId, 256)));
        }
        return new(Label(report.SessionId, 256), rows.ToArray(), total) { Live = report.Subagents.Count(row => row.CanInterrupt) };
    }

    private async Task<int> GatewayWorkersAsync(GatewayClient client, string sessionId, WorkerCommand command,
        CancellationToken token)
    {
        string[] secrets = TerminalSecrets();
        bool mutation = false;
        try
        {
            if (command.Verb == WorkerVerb.Transcript)
            {
                var page = await client.ReadSubagentTranscriptAsync(sessionId, command.Id, limit: 20, cancellationToken: token);
                return WorkerTranscript(page, secrets);
            }

            var roster = await client.ListSubagentsAsync(sessionId, token);
            if (command.Verb is WorkerVerb.List or WorkerVerb.Watch)
            {
                string? previous = null;
                for (int pass = 0; ; pass++)
                {
                    var report = GatewayWorkerReport(roster, secrets);
                    if (Interactive)
                    {
                        _reviewedWorkers.Clear();
                        foreach (var worker in roster.Subagents.Where(item => report.Workers.Any(row => row.Id == item.SubagentId)))
                            _reviewedWorkers[worker.SubagentId] = worker;
                    }
                    string display = report.Display();
                    if (display != previous) Print(report, display);
                    if (command.Verb == WorkerVerb.List || report.Live == 0) return 0;
                    if (pass == 59)
                    {
                        diagnostics.WriteLine("Watch limit reached. Run the command again for a new snapshot.");
                        return 0;
                    }
                    previous = display;
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                    roster = await client.ListSubagentsAsync(sessionId, token);
                }
            }

            // Only a live, owner-issued roster entry can authorize a control. Historical outcomes are display-only.
            var child = roster.Subagents.SingleOrDefault(item => item.SessionId == sessionId && item.SubagentId == command.Id);
            if (command.Verb == WorkerVerb.Tail)
            {
                if (child == null) throw new InvalidOperationException();
                var tail = await client.ReadSubagentTailAsync(child, token);
                return PrintWorkerTail(TerminalText.Visible(sessionId, secrets, 256), TerminalText.Visible(command.Id, secrets, 256),
                    tail.Available, TerminalText.Visible(tail.Text, secrets, 16_384, multiline: true), tail.Truncated || tail.Text.Length > 16_384);
            }
            if (child == null || (command.Verb == WorkerVerb.Steer ? !child.CanSteer : !child.CanInterrupt))
                return WorkerReceipt(sessionId, command, false);
            if (_reviewedWorkers.TryGetValue(command.Id, out var reviewed))
                child = reviewed; // The gateway client verifies the selected identity again at dispatch.
            mutation = true;
            bool accepted = command.Verb == WorkerVerb.Steer
                ? (await client.SteerSubagentAsync(child, command.Text, token)).Queued
                : (await client.InterruptSubagentAsync(child, token)).Found;
            return WorkerReceipt(sessionId, command, accepted);
        }
        catch (GatewayRpcException ex) when (ex.Code == -32601)
        {
            throw new InvalidOperationException("This gateway does not support that worker operation.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            throw new InvalidOperationException(mutation
                ? "The gateway did not confirm the worker command. Check its status before trying again."
                : "Worker information is unavailable. Check this session and the exact worker ID.");
        }
    }

    private int WorkerTranscript(GatewaySubagentTranscript page, string[] secrets)
    {
        var rows = page.Messages.Where(row => page.Available && row.Role is "assistant" or "user")
            .TakeLast(20).Select(row => new
            {
                row.Role, row.Sequence, preview = page.PreviewSequences.Contains(row.Sequence),
                text = TerminalText.Visible(AttachedContext.Original(row.Content), secrets, 1000, multiline: true)
            }).ToArray();
        string sessionId = TerminalText.Visible(page.SessionId, secrets, 256);
        string workerId = TerminalText.Visible(page.SubagentId, secrets, 256);
        string header = page.Available ? $"Worker transcript preview   {workerId}" : "Worker transcript unavailable.";
        string text = string.Join('\n', rows.Select(row =>
            $"  {row.Role}{(row.preview ? " (preview)" : "")}\n  │ " + row.text.Replace("\n", "\n  │ ")));
        Print(new { sessionId, workerId, page.Available, page.Running, rows },
            text.Length == 0 ? header : header + "\n" + text);
        return page.Available ? 0 : 1;
    }

    private async Task GatewayWorkersSlashAsync(GatewayClient client, string id, string argument, CancellationToken token)
    {
        try
        {
            var command = WorkerCommand.Parse(argument);
            if (command.ControlsWorker && !CanAsk)
                throw new InvalidOperationException("Use an interactive terminal or gateway agents SESSION_ID for controls.");
            if (command.Verb == WorkerVerb.Watch)
            {
                if (_editor == null)
                    throw new InvalidOperationException("Use gateway agents SESSION_ID watch outside a plain terminal chat.");
                _gatewayWatch = !_gatewayWatch;
                diagnostics.WriteLine(_gatewayWatch ? "Worker updates on." : "Worker updates off.");
                if (!_gatewayWatch) return;
                command = new(WorkerVerb.List);
            }
            await GatewayWorkersAsync(client, id, command, token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine(SafeError(ex));
        }
    }
}
