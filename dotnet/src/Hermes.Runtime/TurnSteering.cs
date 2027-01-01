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
    private int _accepted;
    private int _characters;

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
