using System.Threading.Channels;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<string> NativeTurnAsync(Conversation chat, string id, string text, string? model,
        IReadOnlyList<ChatAttachment>? attachments, TurnCallbacks callbacks, CancellationToken token,
        QueueClaim? queued = null, Preferences? expectedSettings = null)
    {
        string Complete(ChatMessage answer)
        {
            if (answer.IsError) chat.Permit = null;
            return answer.Content;
        }

        if (_editor is not { } editor)
            return Complete(await _host.SendAsync(id, text, callbacks, attachments, token,
                unattended: !CanAsk, modelOverride: model, expectedSettings: expectedSettings, queued: queued));

        // Only this event loop touches the live terminal. In particular a pending steering key read
        // is handed to the approval editor, never allowed to race it for an answer.
        using var steering = new TurnSteering();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var mode = LocalTerminal && CanReviewLocalInput && chat.Live == null && callbacks.LiveReply == null &&
            chat.Browser == null && callbacks.Browser == null && chat.Reasoning == null && callbacks.Reasoning == null
            ? _host.BusyInput.Current : BusyInputMode.Default;
        var busy = new BusyInputTurn(steering, mode);
        bool accepting = false;
        bool pendingNote = false;
        var events = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
        var receipts = new List<Task>();
        void Post(Action action) => events.Writer.TryWrite(() => { action(); return Task.CompletedTask; });

        var updates = new WorkerUpdates(diagnostics);
        int refresh = 0;
        void Changed(string sessionId)
        {
            if (sessionId != id || Interlocked.Exchange(ref refresh, 1) != 0) return;
            Post(() =>
            {
                Interlocked.Exchange(ref refresh, 0);
                updates.Show(NativeWorkers(id, history: false).Workers, chat.WatchWorkers);
            });
        }

        async Task DeliveryToWorkerAsync(string worker, Task<bool> delivered)
        {
            bool received = await delivered;
            Post(() => diagnostics.WriteLine($"\nWorker {worker}   " +
                (received ? "Steering note delivered." : "Steering note was not delivered.")));
        }

        void Workers(string arguments)
        {
            try
            {
                NativeWorkerCommand(chat, WorkerCommand.Parse(arguments),
                    (worker, delivery) => receipts.Add(DeliveryToWorkerAsync(worker, delivery)));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { diagnostics.WriteLine(SafeError(ex)); }
        }

        async Task<T> Ask<T>(Func<Task<T>> read, CancellationToken ct)
        {
            var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            events.Writer.TryWrite(async () =>
            {
                if (ct.IsCancellationRequested)
                    return;
                try
                {
                    editor.DiscardTypeahead();
                    answer.TrySetResult(await read());
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { answer.TrySetException(ex); }
            });
            return await answer.Task.WaitAsync(ct);
        }

        async Task DeliveryAsync(Task<ChatMessage?> committed)
        {
            var row = await committed;
            Post(() => diagnostics.WriteLine(row == null ? "\nSteering note was not delivered." :
                $"\nSteering note saved at message {row.Sequence}."));
        }

        async Task ComposeAsync(char first)
        {
            diagnostics.WriteLine(chat.Browser != null
                ? "\nUse /browser status, /browser disconnect, /agents, /stop or /pause and press Enter."
                : "\nUse /steer, /q, /stop, /btw, /bg, /review, /agents, /verbose, /busy or /pause and press Enter. Output resumes after this line.");
            string? line = await editor.ReadAsync(lifetime.Token, "add", first == '/' ? "/" : "/steer ");
            if (string.IsNullOrWhiteSpace(line))
                return;
            var (command, argument) = SplitCommand(line);
            if (command == "/browser")
            {
                if (!PrivateWriteTerminal || editor.Recalled || line.Any(char.IsControl) ||
                    !BrowserControl(chat, argument))
                    diagnostics.WriteLine("During a reply type /browser status or /browser disconnect.");
                return;
            }
            if (chat.Browser != null && command is not ("/stop" or "/pause" or "/agents" or "/tasks"))
            {
                diagnostics.WriteLine(ReaderOnly);
                return;
            }
            if (command is "/verbose" or "/focus")
            {
                if (command == "/focus") diagnostics.WriteLine("Use /verbose focus [on|off|status] instead of /focus.");
                else
                {
                    try { ChangeProgress(line, argument, active: true); }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        diagnostics.WriteLine(SafeError(ex));
                    }
                }
                return;
            }
            if (command == "/live" && !HasLiveInvitation(line))
            {
                if (!LiveControl(chat, argument))
                    diagnostics.WriteLine("During a reply use /live status or /live stop.");
                return;
            }
            if (command == "/busy")
            {
                try { BusyCommand(chat, argument, active: true); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { diagnostics.WriteLine(SafeError(ex)); }
                return;
            }
            if (WriteControlReason(line) is { } refusal)
            {
                diagnostics.WriteLine(refusal);
                return;
            }
            if (IdleCommand(command))
            {
                diagnostics.WriteLine(IdleCommandHint);
                return;
            }
            if (BackgroundCommand.IsCommand(command))
            {
                await PrivateJobAsync(chat, command, argument, lifetime.Token, active: true);
                return;
            }
            if (command is "/draft" or "/plan" or "/init" or "/prompt" or "/compose" or "/save" or "/diff" || IsSessionCommand(command))
            {
                diagnostics.WriteLine($"Wait for this reply and the pending queue to finish before using {command}.");
                return;
            }
            if (command == "/btw")
            {
                await SideQuestionAsync(chat.Questions, id, argument, model: model, active: true);
                return;
            }
            if (command is "/agents" or "/tasks")
            {
                Workers(argument);
                return;
            }
            if (command == "/pause")
            {
                try
                {
                    PauseSlash(argument, active: true);
                    if (_host.Pause.IsPaused) HoldPrivateQueue(chat);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { diagnostics.WriteLine(SafeError(ex)); }
                return;
            }
            if (!QueueCommand.IsCommand(line))
            {
                if (mode != BusyInputMode.Default)
                {
                    Keep(line, "Use this command at an idle prompt.");
                    return;
                }
                editor.SaveDraft(line, steering: true);
                diagnostics.WriteLine("Saved as a draft for the next prompt.");
                return;
            }
            try
            {
                var request = QueueCommand.Parse(line);
                GuardWriteControl(request.Text);
                if (request.Action != QueueAction.Steer)
                    await PrivateQueueAsync(chat, request, lifetime.Token, active: true);
                else if (LocalTerminal && steering.TrySubmit(request.Text, out var delivery))
                {
                    receipts.Add(DeliveryAsync(delivery));
                    diagnostics.WriteLine("Steering note queued.");
                }
                else diagnostics.WriteLine("The active turn cannot accept this note. Nothing was sent or saved.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !lifetime.IsCancellationRequested)
            {
                diagnostics.WriteLine(SafeError(ex));
            }
        }

        var forwarded = callbacks with
        {
            Steering = steering,
            Committed = row => Post(() =>
            {
                if (row.Role == "user" && !accepting)
                {
                    if (chat.SendingBusyDraft == id) chat.BusyDrafts.Remove(id);
                    if (mode != BusyInputMode.Default)
                    {
                        editor.DiscardTypeahead();
                        diagnostics.WriteLine("Busy input · " + BusyInputSettings.Describe(mode));
                    }
                    accepting = true;
                }
                callbacks.Committed?.Invoke(row);
            }),
            Delta = part => Post(() => callbacks.Delta?.Invoke(part)),
            Warning = warning => Post(() => callbacks.Warning?.Invoke(warning)),
            Usage = usage => Post(() => callbacks.Usage?.Invoke(usage)),
            Approve = (request, ct) => busy.PromptAsync(() => Ask(() => ApproveAsync(request, ct), ct)),
            ReviewSnapshot = callbacks.Browser == null ? null :
                (request, ct) => busy.PromptAsync(() => Ask(() => ApproveTerminalSelectionAsync(request, ct), ct)),
            Ask = (question, ct) => busy.PromptAsync(() => Ask(() => AskAsync(question, ct), ct))
        };
        _host.WorkersChanged += Changed;
        var running = _host.SendAsync(id, text, forwarded, attachments, lifetime.Token, modelOverride: model,
            expectedSettings: expectedSettings, queued: queued);
        void Keep(string line, string message)
        {
            if (IsGoalInput(line))
            {
                diagnostics.WriteLine(GoalContractRefusal);
                return;
            }
            if (HasLiveInvitation(line))
            {
                diagnostics.WriteLine(InvitationRefusal);
                return;
            }
            if (!chat.BusyDrafts.TryAdd(id, line))
            {
                diagnostics.WriteLine("Another busy draft is already held. Use /draft after this reply.");
                return;
            }
            diagnostics.WriteLine(message + " " + BusyDraftHint);
        }

        async Task DeliverBusyAsync(string line, Task<ChatMessage?> delivery)
        {
            var saved = await delivery;
            Post(() =>
            {
                pendingNote = false;
                if (saved == null) Keep(line, "Steering did not reach this turn.");
                else diagnostics.WriteLine($"Steering note saved at message {saved.Sequence}.");
            });
        }

        async Task BusyLineAsync(char first)
        {
            if (editor.HasDraft || chat.BusyDrafts.ContainsKey(id) || pendingNote || !accepting || busy.Begin() is not { } review)
            {
                editor.DiscardTypeahead();
                diagnostics.WriteLine("Wait for this reply or review the existing draft. Nothing was sent.");
                return;
            }
            var line = await editor.ReadAsync(lifetime.Token, "busy", first.ToString());
            editor.DiscardTypeahead();
            if (string.IsNullOrWhiteSpace(line)) return;
            const string kept = "This input could not be applied to the original turn.";
            bool admitted = false;
            Task? admission = null;
            try
            {
                if (!BusyInputSettings.Plain(line) || _host.Pause.IsPaused || _host.BusyInput.Current != mode ||
                    chat.Session?.Id != id || chat.Live != null || _host.Store.Get(id) is not { Archived: false, ApiManaged: false })
                {
                    Keep(line, kept);
                    return;
                }
                var queuedIds = _host.Store.QueuedInputs(id).Select(item => item.Id).ToArray();
                if (chat.Permit != null && !chat.Permit.Order.SequenceEqual(queuedIds)) HoldPrivateQueue(chat);
                busy.TryAdmit(review, () =>
                {
                    if (running.IsCompleted || lifetime.IsCancellationRequested || _host.Pause.IsPaused) return;
                    if (mode == BusyInputMode.Queue)
                    {
                        admission = EnqueuePrivateAsync(chat, id, line, queuedIds, active: true, lifetime.Token);
                        return;
                    }
                    if (mode == BusyInputMode.Steer)
                    {
                        if (callbacks.Fast != null || queuedIds.Length != 0 ||
                            !steering.TrySubmit(line, out var delivery)) return;
                        pendingNote = true;
                        admitted = true;
                        receipts.Add(DeliverBusyAsync(line, delivery));
                        diagnostics.WriteLine("Steering note queued.");
                        return;
                    }
                    lock (_turnLock)
                    {
                        if (mode != BusyInputMode.Interrupt || _turn == null || _turn.Token != token ||
                            _turn.IsCancellationRequested || running.IsCompleted || !steering.TryCloseForInterrupt()) return;
                        HoldPrivateQueue(chat);
                        admitted = true;
                        Keep(line, "Stopping this turn. Queued work will stay on hold.");
                        receipts.Add(_turn.CancelAsync());
                    }
                });
                if (admission != null)
                {
                    await admission;
                    admitted = true;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                diagnostics.WriteLine(SafeError(ex));
            }
            if (!admitted) Keep(line, kept);
        }

        Task<bool>? readable = null;
        try
        {
            while (!running.IsCompleted && !lifetime.IsCancellationRequested)
            {
                while (events.Reader.TryRead(out var pending))
                    await pending();
                if (running.IsCompleted)
                    break;
                readable ??= events.Reader.WaitToReadAsync(lifetime.Token).AsTask();
                var key = editor.PendingKey;
                var side = chat.Questions.Ready;
                var ready = side == null ? await Task.WhenAny(running, readable, key) :
                    await Task.WhenAny(running, readable, key, side);
                if (ready == side)
                    chat.Questions.PublishReady();
                else if (ready == readable)
                {
                    await readable;
                    readable = null;
                }
                else if (ready == key)
                {
                    var pressed = await editor.NextKeyAsync(lifetime.Token);
                    if (pressed.Paste is { } paste)
                    {
                        if (mode == BusyInputMode.Default) editor.StagePaste(paste);
                        else
                        {
                            editor.DiscardTypeahead();
                            if (paste.Length != 0) Keep(paste, "Pasted input cannot control a running turn.");
                        }
                    }
                    else if (IdleKey(pressed))
                        diagnostics.WriteLine(IdleCommandHint);
                    else if (pressed.Key == ConsoleKey.T && pressed.Modifiers.HasFlag(ConsoleModifiers.Control))
                        Workers("watch");
                    else if (pressed.KeyChar == '/' || pressed.Key == ConsoleKey.G && pressed.Modifiers.HasFlag(ConsoleModifiers.Control))
                        await ComposeAsync(pressed.KeyChar);
                    else if (mode != BusyInputMode.Default && !char.IsControl(pressed.KeyChar) &&
                        (pressed.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) == 0)
                        await BusyLineAsync(pressed.KeyChar);
                    else if (!char.IsControl(pressed.KeyChar))
                    {
                        diagnostics.WriteLine("\nUse Ctrl+G or /steer to adjust this turn.");
                        editor.DiscardTypeahead();
                    }
                }
            }
            return Complete(await running);
        }
        finally
        {
            _host.WorkersChanged -= Changed;
            if (!running.IsCompleted)
            {
                await lifetime.CancelAsync();
                try { await running; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            steering.Dispose();
            await Task.WhenAll(receipts);
            events.Writer.TryComplete();
            while (events.Reader.TryRead(out var remaining))
                await remaining();
            if (mode != BusyInputMode.Default) editor.DiscardTypeahead();
        }
    }
}
