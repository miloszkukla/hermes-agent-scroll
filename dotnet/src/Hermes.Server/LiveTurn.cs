using System.Text;
using Hermes.Core;

namespace Hermes.Server;

/// <summary>
/// A single producer and any number of HTTP followers. Slow readers coalesce deltas
/// from one shared buffer instead of accumulating an unbounded queue per connection.
/// </summary>
internal sealed class LiveTurn(TurnState initial, CancellationTokenSource? cancellation = null)
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _text = new();
    private readonly TaskCompletionSource<TurnState> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _change = Signal();
    private long _input, _output;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TurnState Initial => initial;
    internal Task<TurnState> Completion => _done.Task;
    internal CancellationToken Token => cancellation?.Token ?? CancellationToken.None;

    internal static LiveTurn Replay(TurnState state)
    {
        if (state.Status == "in_progress")
            state = state with { Status = "failed", Error = "This turn did not finish." };
        var turn = new LiveTurn(state);
        turn.Finish(state);
        return turn;
    }

    internal void Cancel()
    {
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { } // The turn completed while cancellation was arriving.
    }

    internal void Append(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_gate)
        {
            _text.Append(text);
            _change.TrySetResult();
            _change = Signal();
        }
    }

    internal void Count(TokenUsage usage)
    {
        lock (_gate)
        {
            _input += usage.InputTokens;
            _output += usage.OutputTokens;
        }
    }

    internal TurnState Snapshot()
    {
        lock (_gate)
            return Completion.IsCompletedSuccessfully ? Completion.Result :
                initial with { Text = _text.ToString(), Input = _input, Output = _output };
    }

    internal (string Chunk, Task Changed, TurnState? Final) Read(int cursor)
    {
        lock (_gate)
        {
            var final = Completion.IsCompletedSuccessfully ? Completion.Result : null;
            int count = _text.Length - cursor;
            // Some tokenizers split one Unicode scalar between callbacks. Keep the
            // leading surrogate until its partner arrives rather than emit U+FFFD.
            if (final is null && count > 0 && char.IsHighSurrogate(_text[^1])) count--;
            return (_text.ToString(cursor, count), _change.Task, final);
        }
    }

    internal void Finish(TurnState state)
    {
        lock (_gate)
        {
            // Providers may return the final message without sending every delta.
            if (state.Text.Length > _text.Length && state.Text.StartsWith(_text.ToString(), StringComparison.Ordinal))
                _text.Append(state.Text.AsSpan(_text.Length));
            _done.TrySetResult(state);
            _change.TrySetResult();
        }
        cancellation?.Dispose();
    }
}
