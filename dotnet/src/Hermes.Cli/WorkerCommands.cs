using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private WorkerReport NativeWorkers(string id, bool history = true)
    {
        var secrets = TerminalSecrets();
        var rows = new List<WorkerRow>();
        foreach (var child in _host.Workers(id))
        {
            bool running = child.State == WorkerState.Running;
            rows.Add(new(child.Id, child.State.ToString().ToLowerInvariant(), running || child.State == WorkerState.Stopping,
                child.CanSteer && !_host.Pause.IsPaused, running,
                TerminalText.Visible(child.Goal, secrets), TerminalText.Visible(child.Model, secrets), TerminalText.Visible(child.Activity.LastOrDefault()?.Text, secrets),
                Tools: child.ToolCount, Number: child.Index, StartedAt: child.StartedAt, BatchId: child.BatchId));
        }
        if (history)
        {
            var known = rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var outcome in _host.WorkerOutcomes(id))
            {
                if (known.Contains(outcome.Id)) continue;
                rows.Add(new(outcome.Id, outcome.Status.ToString().ToLowerInvariant(), outcome.Status == WorkerStatus.Running,
                    false, false, Number: outcome.Number, StartedAt: outcome.StartedAt, BatchId: outcome.BatchId));
            }
        }
        return new(id, rows.Take(WorkerLimit).ToArray(), rows.Count);
    }

    private int NativeWorkerRead(string id, WorkerCommand command)
    {
        if (command.Verb == WorkerVerb.List)
        {
            var report = NativeWorkers(id);
            return Print(report, report.Display());
        }
        if (command.Verb != WorkerVerb.Tail)
            throw new ArgumentException("Local history supports status and tail ID. Full worker transcripts are not stored.");
        var child = _host.Workers(id).FirstOrDefault(row => row.Id == command.Id);
        var outcome = _host.WorkerOutcome(id, command.Id);
        var lines = child?.Activity.Select(item => $"{item.At.LocalDateTime:HH:mm:ss}   {item.Text}").ToList() ?? [];
        if (!string.IsNullOrEmpty(outcome?.Summary)) lines.Add("Summary\n" + outcome.Summary);
        if (child == null && outcome == null)
            throw new InvalidOperationException("No matching worker in this chat.");
        string text = string.Join('\n', lines);
        return PrintWorkerTail(id, command.Id, lines.Count != 0, TerminalText.Visible(text, TerminalSecrets(), 16_384, multiline: true),
            text.Length > 16_384);
    }

    private void NativeWorkerCommand(Conversation chat, WorkerCommand command, Action<string, Task<bool>>? observe = null)
    {
        if (command.Verb == WorkerVerb.Watch)
        {
            if (_editor == null)
                throw new InvalidOperationException("Live updates require an interactive editor. Use /agents for a snapshot.");
            chat.WatchWorkers = !chat.WatchWorkers;
            diagnostics.WriteLine(chat.WatchWorkers ? "Worker updates on. Press Ctrl+T during a turn to hide them." : "Worker updates off.");
            if (!chat.WatchWorkers || chat.Session == null) return;
            command = new(WorkerVerb.List);
        }
        if (chat.Session == null)
        {
            if (command.Verb != WorkerVerb.List) throw new InvalidOperationException("Choose a private chat first.");
            output.WriteLine("No delegated workers in this chat.");
            return;
        }
        string id = chat.Session.Id;
        if (!command.ControlsWorker)
        {
            NativeWorkerRead(id, command);
            return;
        }
        if (!CanReviewLocalInput || observe == null && _editor?.RestoredSteering == true)
            throw new InvalidOperationException("Use an interactive terminal to control a live worker.");
        if (command.Verb == WorkerVerb.Stop)
        {
            WorkerReceipt(id, command, _host.CancelWorker(id, command.Id));
            return;
        }

        bool accepted = _host.TrySteerWorker(id, command.Id, command.Text, out var delivered);
        WorkerReceipt(id, command, accepted);
        if (accepted) observe?.Invoke(command.Id, delivered);
    }
}
