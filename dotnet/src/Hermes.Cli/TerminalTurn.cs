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
            diagnostics.WriteLine("\nUse /steer, /q, /stop, /btw, /bg, /review, /agents or /pause and press Enter. Output resumes after this line.");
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
            if (command == "/live" && !HasLiveInvitation(line))
            {
                if (!LiveControl(chat, argument))
                    diagnostics.WriteLine("During a reply use /live status or /live stop.");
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
            if (command is "/plan" or "/init" or "/prompt" or "/compose" or "/save" or "/diff" || IsSessionCommand(command))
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
            Committed = row => Post(() => callbacks.Committed?.Invoke(row)),
            Delta = part => Post(() => callbacks.Delta?.Invoke(part)),
            Warning = warning => Post(() => callbacks.Warning?.Invoke(warning)),
            Usage = usage => Post(() => callbacks.Usage?.Invoke(usage)),
            Approve = (request, ct) => Ask(() => ApproveAsync(request, ct), ct),
            ReviewSnapshot = callbacks.Browser == null ? null :
                (request, ct) => Ask(() => ApproveTerminalSelectionAsync(request, ct), ct),
            Ask = (question, ct) => Ask(() => AskAsync(question, ct), ct)
        };
        _host.WorkersChanged += Changed;
        var running = _host.SendAsync(id, text, forwarded, attachments, lifetime.Token, modelOverride: model,
            expectedSettings: expectedSettings, queued: queued);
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
                        editor.StagePaste(paste);
                    else if (IdleKey(pressed))
                        diagnostics.WriteLine(IdleCommandHint);
                    else if (pressed.Key == ConsoleKey.T && pressed.Modifiers.HasFlag(ConsoleModifiers.Control))
                        Workers("watch");
                    else if (pressed.KeyChar == '/' || pressed.Key == ConsoleKey.G && pressed.Modifiers.HasFlag(ConsoleModifiers.Control))
                        await ComposeAsync(pressed.KeyChar);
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
        }
    }
}
