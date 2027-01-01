using Hermes.Core;

namespace Hermes.Server;

internal sealed partial class TurnService
{
    internal const int MaximumPendingPerSession = 12;
    private const int MaximumRetainedCharacters = 32 * 1024 * 1024;

    private sealed class Pending(LiveTurn turn, ChatMessage prompt, Task<ChatMessage?>? transfer, int characters)
    {
        internal LiveTurn Turn => turn;
        internal ChatMessage Prompt => prompt;
        internal Task<ChatMessage?>? Transfer { get; set; } = transfer;
        internal int Characters => characters;
    }

    // Only the active detached HTTP owner can have followers. Its lease and worker
    // slot cover the FIFO. Prompts stay in memory until the host commits their rows.
    private readonly List<Pending> _pending = [];
    internal int PendingCount { get { lock (_gate) return _pending.Count; } }

    private LiveTurn? Live(string id) =>
        _active.GetValueOrDefault(id) ?? _pending.Find(item => item.Turn.Initial.Id == id)?.Turn;

    internal bool Steer(LiveTurn turn, string input, string? key, Action ensureRunning) =>
        turn.Steer(input, key, () =>
        {
            ensureRunning();
            registry.RequireHttpDispatch(turn.Initial.Session);
        });

    private LiveTurn? Enqueue(TurnInput input, string? signature)
    {
        var session = input.Session ?? (input.Conversation == null ? null : _ledger.Lookup(input.Conversation));
        if (session == null) return null;
        var head = _active.Values.FirstOrDefault(turn => turn.Initial.Session == session && turn.DetachedSettings != null);
        if (head == null) return null;
        // Repeat the normal session, workspace, archive and transcript checks here.
        Resolve(input with { Session = session, Conversation = null }, null, null);
        registry.RequireHttpDispatch(session);
        if (!head.Accepts(host.Settings)) throw ApiError.Conflict("The server settings changed during this run.");
        int characters = input.Prompt.Content.Length + (input.Prompt.Attachments?.Sum(a => a.DataBase64.Length) ?? 0);
        if (_pending.Count(item => item.Turn.Initial.Session == session) >= MaximumPendingPerSession ||
            _pending.Sum(item => item.Characters) + characters > MaximumRetainedCharacters)
            throw new ApiError("The HTTP run queue is full.", 429, "queue_full");

        var queued = new TurnState("run_" + Guid.NewGuid().ToString("N"), TurnKind.Run, session, HermesApi.Model,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "queued", Delivery: input.IfBusy == null ? null : "queued", WasQueued: true);
        _ledger.Admit(queued, input.RetryKey, signature);
        Task<ChatMessage?>? transfer = null;
        var state = queued;
        if (input.IfBusy == "steer" && input.Prompt.Attachments == null && input.History.Count == 0)
        {
            // Reserve the entire transfer before offering its text. A crash in this
            // interval must never claim that the input was definitely not delivered.
            var steering = queued with { Status = "steering", Delivery = "steered" };
            if (RecordDecision(steering))
            {
                transfer = head.Transfer(input.Prompt.Content);
                if (transfer != null) state = steering;
                else if (!RecordDecision(queued))
                {
                    // The initial receipt already exists. Never encourage an unkeyed
                    // resend or run an action whose disposition cannot be saved.
                    var failed = new LiveTurn(steering);
                    Finish(failed, Undispatched(steering));
                    return failed;
                }
            }
        }
        else if (input.IfBusy == "interrupt")
        {
            var interrupted = queued with { Delivery = "interrupted" };
            if (head.Cancel(() => RecordDecision(interrupted))) state = interrupted;
        }

        var turn = new LiveTurn(state, CancellationTokenSource.CreateLinkedTokenSource(_stop.Token), steerable: true)
        {
            DetachedSettings = head.DetachedSettings
        };
        _pending.Add(new(turn, input.Prompt, transfer, characters));
        return turn;
    }

    private bool RecordDecision(TurnState state)
    {
        try { _ledger.Finish(state); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return false; }
        catch (InvalidDataException) { return false; }
        return true;
    }

    internal TurnState Stop(string id, bool withdraw)
    {
        lock (_gate)
        {
            var turn = Find(id, TurnKind.Run);
            var pending = _pending.Find(item => item.Turn == turn);
            if (pending is { Transfer: null })
            {
                _pending.Remove(pending);
                return Finish(turn, turn.Initial with { Status = "cancelled", Reason = "withdrawn" });
            }
            if (withdraw)
                throw new ApiError("Only a queued run can be withdrawn.", 409, "run_not_cancellable");
            // A transfer shares another run's provider call. Stopping its ID must
            // never cancel that owner or an unrelated successor.
            if (pending != null || turn.Completion.IsCompleted) return turn.Snapshot();
            turn.Cancel();
            return turn.Initial with { Status = "stopping" };
        }
    }

    private static TurnState Undispatched(TurnState state) => state with
    {
        Status = "failed", Reason = "not_dispatched", Error = "This queued turn could not be dispatched."
    };

    private void SettleTransfers(TurnState head)
    {
        foreach (var item in _pending.Where(p => p.Transfer != null && p.Turn.Initial.Session == head.Session).ToArray())
        {
            var state = item.Turn.Initial;
            var transferred = item.Transfer!;
            if (transferred.IsCompletedSuccessfully && transferred.Result == null)
            {
                // A definite negative acknowledgement keeps the original FIFO place.
                // Preserve delivery on the receipt so a retry never acts again.
                var waiting = state with { Status = "queued" };
                try
                {
                    _ledger.Finish(waiting);
                    item.Turn.UpdatePending(waiting);
                    item.Transfer = null;
                    continue;
                }
                catch (Exception) { Finish(item.Turn, Undispatched(waiting)); }
            }
            else
            {
                var row = transferred.IsCompletedSuccessfully ? transferred.Result : null;
                bool answered = row != null && head.Status == "completed" && head.Sequence > row.Sequence;
                Finish(item.Turn, state with
                {
                    Status = answered ? "completed" : head.Status == "cancelled" ? "cancelled" : "failed",
                    SteerEvidence = answered ? "consumed" : row == null ? "unknown" : "needs_confirmation",
                    Error = answered ? null : "Inspect the chat before resending this guidance."
                });
            }
            _pending.Remove(item);
        }
    }

    private Pending? TakeNext(TurnState head, IDisposable lease)
    {
        SettleTransfers(head);
        while (_pending.Find(item => item.Turn.Initial.Session == head.Session) is { } next)
        {
            _pending.Remove(next);
            var state = next.Turn.Initial;
            if (host.Pause.IsPaused)
            {
                // Pending prompts are memory-only. Settle the durable receipt and never
                // start this input silently on resume, reconnect or keyed resubmission.
                Finish(next.Turn, Undispatched(state) with
                {
                    Error = "New work is paused. This input did not start. Submit a new request after resume."
                });
                continue;
            }
            if (!_closing && !_stop.IsCancellationRequested && next.Turn.Accepts(host.Settings))
            {
                try
                {
                    registry.AdvanceTurn(head.Session, lease);
                    // The receipt must stop reporting 'queued' before any provider I/O.
                    var running = state with { Status = "in_progress", Promoted = true };
                    _ledger.Finish(running);
                    next.Turn.UpdatePending(running);
                    _active.Add(state.Id, next.Turn);
                    return next;
                }
                catch (Exception) { /* Refuse dispatch when the lease or receipt is lost. */ }
            }
            Finish(next.Turn, Undispatched(state));
        }
        return null;
    }
}
