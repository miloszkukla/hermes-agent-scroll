using System.Threading.Channels;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<string> NativeTurnAsync(string id, string text, string? model,
        IReadOnlyList<ChatAttachment>? attachments, TurnCallbacks callbacks, CancellationToken token)
    {
        if (_editor is not { } editor)
            return (await _host.SendAsync(id, text, callbacks, attachments, token,
                unattended: !CanAsk, modelOverride: model)).Content;

        // Only this event loop touches the live terminal. In particular a pending steering key read
        // is handed to the approval editor, never allowed to race it for an answer.
        using var steering = new TurnSteering();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var events = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
        var receipts = new List<Task>();
        void Post(Action action) => events.Writer.TryWrite(() => { action(); return Task.CompletedTask; });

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
            diagnostics.WriteLine("\nUse /steer TEXT and press Enter. Output resumes after this line.");
            string? line = await editor.ReadAsync(lifetime.Token, "add", first == '/' ? "/" : "/steer ");
            if (string.IsNullOrWhiteSpace(line))
                return;
            if (!line.StartsWith("/steer ", StringComparison.OrdinalIgnoreCase))
            {
                editor.SaveDraft(line);
                diagnostics.WriteLine("Saved as a draft for the next prompt.");
                return;
            }
            string note = line[7..].Trim();
            if (note.Length == 0)
                return;
            if (steering.TrySubmit(note, out var delivery))
            {
                receipts.Add(DeliveryAsync(delivery));
                diagnostics.WriteLine("Steering note queued.");
            }
            else
            {
                editor.SaveDraft(note);
                diagnostics.WriteLine("The active turn cannot accept this note. Saved as a draft.");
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
            Ask = (question, ct) => Ask(() => AskAsync(question, ct), ct)
        };
        var running = _host.SendAsync(id, text, forwarded, attachments, lifetime.Token, modelOverride: model);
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
                var ready = await Task.WhenAny(running, readable, key);
                if (ready == readable)
                {
                    await readable;
                    readable = null;
                }
                else if (ready == key)
                {
                    var pressed = await editor.NextKeyAsync(lifetime.Token);
                    if (pressed.KeyChar == '/' || pressed.Key == ConsoleKey.G && pressed.Modifiers.HasFlag(ConsoleModifiers.Control))
                        await ComposeAsync(pressed.KeyChar);
                    else if (!char.IsControl(pressed.KeyChar))
                    {
                        diagnostics.WriteLine("\nUse Ctrl+G or /steer to adjust this turn.");
                        editor.DiscardTypeahead();
                    }
                }
            }
            return (await running).Content;
        }
        finally
        {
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
