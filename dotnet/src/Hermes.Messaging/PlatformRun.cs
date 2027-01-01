namespace Hermes.Messaging;

/// <summary>One owner run. A pause only closes admission to the next reconnect attempt.</summary>
internal sealed class PlatformRun : IDisposable
{
    internal static readonly string[] States = ["", "connecting", "connected", "retrying", "paused", "failed"];

    private sealed class Slot
    {
        internal string State = "connecting";
        internal int Attempts;
        internal long Revision = 1;
        internal long Due;
        internal int Delay = 2;
        internal TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Transition(string state)
        {
            State = state;
            Revision++;
            Changed.TrySetResult();
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Slot> _slots;
    private readonly PlatformLink _link;
    private readonly CancellationToken _stop;
    private bool _closed;
    internal int Count => _slots.Count;

    internal static PlatformRun Start(string databasePath, IReadOnlyList<string> names, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        if (names.Count < 1 || names.Count > PlatformControls.Names.Length ||
            names.Distinct().Count() != names.Count || names.Any(name => !PlatformControls.Names.Contains(name)))
            throw new ArgumentException("Only distinct native messaging platforms are supported.");
        try { return new(databasePath, names, stop); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException("Cannot start private platform controls. Check the profile and running messaging host.");
        }
    }

    private PlatformRun(string database, IReadOnlyList<string> names, CancellationToken stop)
    {
        _stop = stop;
        _slots = names.ToDictionary(name => name, _ => new Slot(), StringComparer.Ordinal);
        _link = PlatformLink.Start(Path.GetFullPath(database), Query);
    }

    private PlatformSnapshot? Query(string owner, string? name, bool pause, long revision)
    {
        lock (_gate)
        {
            if (_closed || _stop.IsCancellationRequested) return null;
            if (name != null)
            {
                if (!_slots.TryGetValue(name, out Slot? slot) || slot.Revision != revision ||
                    slot.State != (pause ? "retrying" : "paused")) return null;
                if (!pause) (slot.Attempts, slot.Due, slot.Delay) = (0, 0, 2);
                slot.Transition(pause ? "paused" : "retrying");
            }
            return new(true, _slots.Select(pair => new PlatformStatus(owner, pair.Key, pair.Value.State,
                pair.Value.Attempts, pair.Value.Revision)));
        }
    }

    internal void Connected(string name)
    {
        lock (_gate)
        {
            var slot = _slots[name];
            if (_closed || slot.State != "connecting") return;
            slot.Attempts = 0;
            slot.Transition("connected");
        }
    }

    internal void Failed(string name)
    {
        lock (_gate)
        {
            if (!_closed) _slots[name].Transition("failed");
        }
    }

    internal int Retry(string name, bool reset = false)
    {
        lock (_gate)
        {
            var slot = _slots[name];
            if (_closed || slot.State is not ("connecting" or "connected")) throw new InvalidOperationException();
            slot.Attempts = reset ? 1 : Math.Min(1_000_000, slot.Attempts + 1);
            int seconds = reset ? 2 : slot.Delay;
            slot.Delay = Math.Min(60, seconds * 2);
            slot.Due = Environment.TickCount64 + seconds * 1000;
            slot.Transition("retrying");
            return seconds;
        }
    }

    // The local operator and the retry loop pass through the same gate. Once
    // admitted, an attempt keeps its original token and runs to completion.
    internal async Task AdmitRetryAsync(string name, CancellationToken token)
    {
        using var lifetime = _stop.CanBeCanceled && _stop != token
            ? CancellationTokenSource.CreateLinkedTokenSource(_stop, token) : null;
        token = lifetime?.Token ?? token;
        while (true)
        {
            Task changed;
            long wait;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                _stop.ThrowIfCancellationRequested();
                if (_closed) throw new OperationCanceledException(token);
                var slot = _slots[name];
                if (slot.State is not ("retrying" or "paused")) throw new InvalidOperationException();
                wait = slot.State == "paused" ? Timeout.Infinite : Math.Max(0, slot.Due - Environment.TickCount64);
                if (wait == 0)
                {
                    slot.Transition("connecting");
                    return;
                }
                changed = slot.Changed.Task;
            }
            try { await changed.WaitAsync(TimeSpan.FromMilliseconds(wait), token).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            foreach (var slot in _slots.Values) slot.Changed.TrySetResult();
        }
        _link.Dispose();
    }
}
