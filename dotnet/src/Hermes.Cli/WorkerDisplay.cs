using System.Text;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const int WorkerLimit = 32;

    // Display changes on the terminal's input loop, never in the middle of an approval or a partially typed line.
    private sealed class WorkerUpdates(TextWriter log)
    {
        private readonly Dictionary<string, WorkerRow> _last = new(StringComparer.Ordinal);
        private bool _hint;
        private int _remaining = 128;

        internal void Show(IEnumerable<WorkerRow> rows, bool enabled)
        {
            foreach (var row in rows)
            {
                if (!enabled)
                {
                    if (!row.Live) continue;
                    if (!_hint) log.WriteLine("\nWorkers running. Use /agents or Ctrl+T to watch.");
                    _hint = true;
                    return;
                }
                if (_remaining == 0) return;
                string label = row.Id == null ? $"Batch {row.BatchId}" : $"Worker {row.Id}";
                if (_last.GetValueOrDefault(label) == row) continue;
                _last[label] = row;
                string detail = string.IsNullOrEmpty(row.Activity) ? row.Goal ?? "" : row.Activity;
                log.WriteLine($"\n{label}   {row.Status}   {detail}");
                if (--_remaining == 0) log.WriteLine("Update limit reached. Use /agents for a fresh snapshot.");
            }
        }
    }

    private sealed record WorkerRow(string? Id, string Status, bool Live, bool CanSteer, bool CanStop,
        string? Goal = null, string? Model = null, string? Activity = null, int? Tools = null,
        int? Number = null, string? ParentId = null, DateTimeOffset? StartedAt = null,
        string? BatchId = null, int? Depth = null);

    private sealed record WorkerReport(string SessionId, WorkerRow[] Workers, int Total)
    {
        public int Live { get; init; } = Workers.Count(row => row.Live);

        public string Display()
        {
            if (Workers.Length == 0) return "No delegated workers in this chat.";
            var text = new StringBuilder($"Delegated workers   {Live} live");
            if (Total > Workers.Length) text.Append($"   •   showing {Workers.Length} of {Total}");
            foreach (var row in Workers)
            {
                text.AppendLine().Append(row.Id ?? $"Batch {row.BatchId}").Append($"   {row.Status}");
                if (row.Number.HasValue) text.Append($"   #{row.Number}");
                if (!string.IsNullOrEmpty(row.ParentId) && row.ParentId != SessionId) text.Append($"   under {row.ParentId}");
                if (!string.IsNullOrEmpty(row.Model)) text.Append($"   {row.Model}");
                if (row.Tools.HasValue) text.Append($"   tools {row.Tools}");
                if (row.CanSteer) text.Append("   steer");
                if (row.CanStop) text.Append("   stop");
                if (!string.IsNullOrEmpty(row.Goal)) text.AppendLine().Append("  │ ").Append(row.Goal);
                if (!string.IsNullOrEmpty(row.Activity)) text.AppendLine().Append("  ↳ ").Append(row.Activity);
            }
            return text.ToString();
        }
    }

    private int PrintWorkerTail(string sessionId, string id, bool available, string text, bool truncated)
    {
        string shown = available ? text : "";
        Print(new { sessionId, workerId = id, available, text = shown, truncated },
            available ? $"Worker {id}{(truncated ? "   •   partial" : "")}\n  │ " + shown.Replace("\n", "\n  │ ") :
                "No activity is available for that worker in this chat.");
        return available ? 0 : 1;
    }

    private int WorkerReceipt(string sessionId, WorkerCommand command, bool accepted)
    {
        bool steer = command.Verb == WorkerVerb.Steer;
        string status = steer ? accepted ? "queued" : "rejected" : accepted ? "requested" : "unavailable";
        string text = steer ? accepted ? "Steering note queued. Delivery is pending." : "Worker did not accept the steering note."
            : accepted ? "Worker stop requested." : "Worker is no longer running or cannot be stopped.";
        var secrets = TerminalSecrets();
        Print(new { sessionId = TerminalText.Visible(sessionId, secrets, 256), workerId = TerminalText.Visible(command.Id, secrets, 256),
            operation = steer ? "steer" : "stop", status }, text);
        return accepted ? 0 : 1;
    }
}
