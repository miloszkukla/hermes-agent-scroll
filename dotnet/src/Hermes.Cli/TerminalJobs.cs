namespace Hermes.Cli;

// Background tasks return data only. The terminal publishes it between commands and approvals.
internal sealed record TerminalJobResult(string Status, string? Text = null);

internal sealed class TerminalJob(string id, string label, Task<TerminalJobResult> result,
    CancellationTokenSource? waiting = null, Task<string>? admission = null,
    Func<string, CancellationToken, Task<bool>>? stop = null)
{
    internal string Id { get; private set; } = id;
    internal Task<string>? Admission { get; private set; } = admission;
    internal string Label { get; } = label;
    internal Task<TerminalJobResult> Result { get; } = result;
    internal bool Connected { get; } = waiting != null;
    internal bool Published { get; set; }
    internal Func<string, CancellationToken, Task<bool>>? Stop { get; private set; } = stop;
    private CancellationTokenSource? _waiting = waiting;
    internal TerminalJobResult Status => Result.IsCompletedSuccessfully ? Result.Result :
        Result.IsCompleted ? new("unavailable") : new(Admission == null ? "running" : "awaiting admission");

    internal void Admit(string taskId)
    {
        Id = taskId;
        Admission = null;
    }

    internal void Release()
    {
        Stop = null;
        if (_waiting == null) return;
        if (Result.IsCompleted) _waiting.Dispose();
        else _ = AbandonAsync(_waiting);
        _waiting = null;

        static async Task AbandonAsync(CancellationTokenSource source)
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { }
            finally { source.Dispose(); }
        }
    }
}

internal sealed class TerminalJobs(TextWriter terminal)
{
    private readonly List<TerminalJob> _rows = [];
    private Task? _next;
    internal IReadOnlyList<TerminalJob> Rows => _rows;

    internal Task? Pending
    {
        get
        {
            if (_next == null)
            {
                var tasks = new List<Task>();
                foreach (var row in _rows.Where(row => !row.Published))
                {
                    if (row.Admission != null) tasks.Add(row.Admission);
                    tasks.Add(row.Result);
                }
                if (tasks.Count != 0) _next = Task.WhenAny(tasks);
            }
            return _next;
        }
    }

    internal void Track(TerminalJob job)
    {
        _rows.Add(job);
        _next = null;
        if (job.Admission == null) Announce(job);
        else terminal.WriteLine("Requesting gateway admission. Continue chatting or use /bg --list.");
        Publish();
    }

    private void Announce(TerminalJob job) =>
        terminal.WriteLine($"{job.Label} {job.Id} accepted. Continue chatting or use /bg --list.");

    internal static string Describe(string label, string id, TerminalJobResult result)
    {
        string heading = $"{label} {id}   {result.Status}";
        return string.IsNullOrWhiteSpace(result.Text) ? heading : heading + "\n  │ " + result.Text.Replace("\n", "\n  │ ");
    }

    internal void Publish()
    {
        foreach (var job in _rows)
        {
            if (job.Published) continue;
            // Read completion first so a racing acknowledgment is announced before its result.
            bool finished = job.Result.IsCompleted;
            if (job.Admission is { IsCompletedSuccessfully: true } ack)
            {
                job.Admit(ack.Result);
                Announce(job);
                _next = null;
            }
            if (!finished) continue;
            job.Published = true;
            job.Release();
            _ = job.Result.Exception;
            terminal.WriteLine("\n" + Describe(job.Label, job.Id, job.Status));
            _next = null;
        }
        // Private jobs have durable profile-scoped receipts. Connected results belong only to this mount.
        _rows.RemoveAll(row => row.Published && (!row.Connected || row.Admission != null));
        while (_rows.Count(row => row.Published) > 20)
            _rows.RemoveAt(_rows.FindIndex(row => row.Published));
    }

    internal void Detach()
    {
        foreach (var job in _rows) job.Release();
        _rows.Clear();
        _next = null;
    }
}
