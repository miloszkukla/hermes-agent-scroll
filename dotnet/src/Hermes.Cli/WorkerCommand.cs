namespace Hermes.Cli;

internal enum WorkerVerb { List, Watch, Tail, Transcript, Steer, Stop }

internal sealed record WorkerCommand(WorkerVerb Verb, string Id = "", string Text = "")
{
    internal const string Usage = "Use /agents [status|watch], /agents tail|transcript|stop ID or /agents steer ID TEXT.";
    internal bool ControlsWorker => Verb is WorkerVerb.Steer or WorkerVerb.Stop;

    internal static WorkerCommand Parse(string arguments)
    {
        var fields = arguments.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Parse(fields.ElementAtOrDefault(0), fields.ElementAtOrDefault(1), fields.ElementAtOrDefault(2));
    }

    internal static WorkerCommand Parse(string? action, string? id, string? text)
    {
        switch (action?.ToLowerInvariant())
        {
            case null or "list" or "status" when id == null && text == null:
                return new(WorkerVerb.List);
            case "watch" when id == null && text == null:
                return new(WorkerVerb.Watch);
            case "pause" or "resume" or "unpause":
                throw new ArgumentException("This chat has no separate pause control for new delegations.");
        }
        if (!TerminalText.ValidId(id)) throw new ArgumentException(Usage);
        if (text != null && !TerminalText.ValidNote(text))
            throw new ArgumentException("Use plain text up to 4,000 characters and 8,192 UTF-8 bytes for a steering note.");
        return action?.ToLowerInvariant() switch
        {
            "tail" when text == null => new(WorkerVerb.Tail, id!),
            "transcript" when text == null => new(WorkerVerb.Transcript, id!),
            "stop" or "interrupt" when text == null => new(WorkerVerb.Stop, id!),
            "steer" when !string.IsNullOrWhiteSpace(text) => new(WorkerVerb.Steer, id!, text.Trim()),
            _ => throw new ArgumentException(Usage)
        };
    }
}
