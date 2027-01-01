using System.Text;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Server;

/// <summary>
/// A single producer and any number of HTTP followers. Slow readers coalesce deltas
/// from one shared buffer instead of accumulating an unbounded queue per connection.
/// </summary>
internal sealed class LiveTurn(TurnState initial, CancellationTokenSource? cancellation = null, bool steerable = false)
{
    private readonly Lock _gate = new();
    private TurnState _state = initial;
    private readonly StringBuilder _text = new();
    private readonly TaskCompletionSource<TurnState> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool>? _promotion = initial.WasQueued
        ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    private TaskCompletionSource _change = Signal();
    private long _input, _output;
    private readonly List<SteerMark> _steers = [.. initial.Steers ?? []];
    private int _committed;
    private bool _stopping, _returned;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TurnState Initial => Volatile.Read(ref _state);
    internal Preferences? DetachedSettings { get; init; }
    internal bool Accepts(Preferences settings) => DetachedSettings is { } expected &&
        settings with { LastSession = expected.LastSession } == expected;
    internal Task<bool>? Promotion => _promotion?.Task;
    internal Task<TurnState> Completion => _done.Task;
    internal CancellationToken Token => cancellation?.Token ?? CancellationToken.None;
    internal TurnSteering? Steering { get; } = steerable ? new TurnSteering() : null;

    internal static LiveTurn Replay(TurnState state)
    {
        if (state.Status is "in_progress" or "queued" or "steering")
            state = state with { Status = "failed", Error = "This turn did not finish." };
        var turn = new LiveTurn(state);
        turn.Finish(state);
        return turn;
    }

    internal void Returned()
    {
        lock (_gate) _returned = true;
    }

    internal bool Cancel(Func<bool>? admit = null)
    {
        lock (_gate)
        {
            if (_stopping || _returned || Completion.IsCompleted || cancellation == null || cancellation.IsCancellationRequested)
                return false;
            // A replacement may stop this exact turn only after its own durable admission.
            if (admit != null && !admit()) return false;
            _stopping = true;
            _ = cancellation.CancelAsync();
            return true;
        }
    }

    internal void UpdatePending(TurnState state)
    {
        lock (_gate)
        {
            Volatile.Write(ref _state, state);
            if (state.Promoted) _promotion!.TrySetResult(true);
        }
    }

    internal Task<ChatMessage?>? Transfer(string text)
    {
        lock (_gate) return Submit(text, null, null);
    }

    private Task<ChatMessage?>? Submit(string text, string? retry, string? signature)
    {
        if (Steering == null || _returned || _stopping || Completion.IsCompleted || Token.IsCancellationRequested ||
            _state.Status != "in_progress" || !Steering.TrySubmit(text, out var committed))
            return null;
        _steers.Add(new(VisibleLength(), retry, signature));
        Notify();
        return committed;
    }

    internal bool Steer(string text, string? key, Action? ensureRunning = null)
    {
        string? retry = key == null ? null : ApiInput.Hash(key);
        string? signature = key == null ? null : ApiInput.Hash(text);
        lock (_gate)
        {
            if (retry != null && _steers.Find(mark => mark.Retry == retry) is { } previous)
            {
                if (previous.Signature != signature)
                    throw new ApiError("The key already describes different guidance.", 409, "idempotency_conflict");
                return true;
            }
            ensureRunning?.Invoke();
            if (Submit(text, retry, signature) == null)
                throw new ApiError("Run is not accepting guidance.", 409, "run_not_accepting_steer");
            return false;
        }
    }

    private void Notify()
    {
        _change.TrySetResult();
        _change = Signal();
    }

    internal void Append(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_gate)
        {
            _text.Append(text);
            Notify();
        }
    }

    internal void Committed(ChatMessage row)
    {
        if (Steering == null || row.Role != "assistant") return;
        lock (_gate)
        {
            // A correction can produce a further assistant message. Preserve the
            // original stream, including providers that omit some or all deltas.
            int sent = _text.Length - _committed;
            if (row.Content.Length > sent && row.Content.StartsWith(_text.ToString(_committed, sent), StringComparison.Ordinal))
            {
                _text.Append(row.Content.AsSpan(sent));
                Notify();
            }
            _committed = _text.Length;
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
                _state with { Text = _text.ToString(), Input = _input, Output = _output,
                    Steers = _steers.Count == 0 ? null : _steers.ToArray() };
    }

    // A marker occupies one stream position but has no corresponding character.
    // A cursor immediately after the marker resumes at the same text offset.
    private int MarkersBefore(int cursor)
    {
        int count = 0;
        while (count < _steers.Count && _steers[count].Offset + count < cursor) count++;
        return count;
    }

    private int VisibleLength() => _text.Length > 0 && !Completion.IsCompleted && char.IsHighSurrogate(_text[^1])
        ? _text.Length - 1 : _text.Length;

    internal bool AtEnd(int eventId)
    {
        lock (_gate)
        {
            int header = _state.Promoted ? 2 : 1;
            int end = VisibleLength() + _steers.Count + header + 1;
            if (eventId == end && Completion.IsCompleted) return true;
            int offset = eventId - header - MarkersBefore(eventId - header);
            if (eventId < 0 || eventId >= end || offset > 0 && char.IsHighSurrogate(_text[offset - 1]))
                throw new ApiError("Invalid Last-Event-ID.");
            return false;
        }
    }

    internal (string Chunk, Task Changed, TurnState? Final, bool Steered) Read(int cursor)
    {
        lock (_gate)
        {
            int seen = MarkersBefore(cursor);
            int offset = cursor - seen;
            if (seen < _steers.Count)
            {
                int count = _steers[seen].Offset - offset;
                return (_text.ToString(offset, count), Task.CompletedTask, null, count == 0);
            }
            var final = Completion.IsCompletedSuccessfully ? Completion.Result : null;
            // Some tokenizers split one Unicode scalar between callbacks. Keep the
            // leading surrogate until its partner arrives rather than emit U+FFFD.
            return (_text.ToString(offset, VisibleLength() - offset), _change.Task, final, false);
        }
    }

    internal void Finish(TurnState state)
    {
        lock (_gate)
        {
            // Providers may return the final message without sending every delta.
            var streamed = state.StreamText ?? state.Text;
            if (streamed.Length > _text.Length && streamed.StartsWith(_text.ToString(), StringComparison.Ordinal))
                _text.Append(streamed.AsSpan(_text.Length));
            Steering?.Dispose();
            _done.TrySetResult(state);
            _promotion?.TrySetResult(state.Promoted);
            _change.TrySetResult();
        }
        cancellation?.Dispose();
    }
}
