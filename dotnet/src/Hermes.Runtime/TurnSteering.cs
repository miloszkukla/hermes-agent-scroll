using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>
/// A single turn's bounded, in-memory input queue. A successful admission does not imply
/// delivery. The returned task resolves to the durable user row, or null if not committed.
/// </summary>
public sealed class TurnSteering : IDisposable
{
    private sealed record Entry(string Text, TaskCompletionSource<ChatMessage?> Source);

    private readonly Lock _gate = new();
    private readonly List<Entry> _pending = [];
    private bool _closed;
    private bool _delivering;
    private bool _finishing;
    private int _accepted;
    private int _characters;

    public bool AcceptsBusyInput { get { lock (_gate) return !_closed && !_finishing; } }

    // Ordinary explicit steering can still request another round. A final
    // answer being published must not be superseded by an implicit interrupt.
    internal void MarkFinalAnswer()
    {
        lock (_gate) _finishing = true;
    }

    // Compete with the loop's final close under its own lock. The caller must
    // cancel only the token source that owns this particular steering inbox.
    public bool TryCloseForInterrupt()
    {
        lock (_gate)
        {
            if (_closed || _finishing || _delivering || _pending.Count != 0) return false;
            _closed = true;
            return true;
        }
    }

    public bool TrySubmit(string text, out Task<ChatMessage?> committed)
    {
        lock (_gate)
        {
            if (_closed || _accepted >= 24 || string.IsNullOrWhiteSpace(text) || text.Length > 262144 ||
                _characters + text.Length > 512 * 1024)
            {
                committed = Task.FromResult<ChatMessage?>(null);
                return false;
            }
            var item = new Entry(text, new(TaskCreationOptions.RunContinuationsAsynchronously));
            _pending.Add(item);
            _accepted++;
            _characters += text.Length;
            committed = item.Source.Task;
            return true;
        }
    }

    /// <summary>Withdrawal is only safe while the input has not been handed to persistence.</summary>
    public bool TryWithdraw(Task<ChatMessage?> committed)
    {
        lock (_gate)
        {
            var index = _pending.FindIndex(e => ReferenceEquals(e.Source.Task, committed));
            if (index < 0) return false;
            var entry = _pending[index];
            _pending.RemoveAt(index);
            entry.Source.SetResult(null);
            return true;
        }
    }

    // Only the agent loop drains. Do so outside tool batches, preserving call/result adjacency.
    internal async Task<bool> DrainAsync(Func<string, Action<ChatMessage>, Task> append, CancellationToken token,
        bool finishIfEmpty = false, bool finalRound = false)
    {
        Entry[] batch;
        lock (_gate)
        {
            if (finalRound || (finishIfEmpty && _pending.Count == 0)) _closed = true;
            if (_pending.Count == 0) return false;
            _finishing = false;
            _delivering = true;
            batch = _pending.ToArray();
            _pending.Clear();
        }
        try
        {
            foreach (var item in batch)
            {
                token.ThrowIfCancellationRequested();
                await append(item.Text, item.Source.SetResult).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            foreach (var item in batch) item.Source.TrySetResult(null);
            lock (_gate) _delivering = false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var entry in _pending) entry.Source.TrySetResult(null);
            _pending.Clear();
        }
    }
}
