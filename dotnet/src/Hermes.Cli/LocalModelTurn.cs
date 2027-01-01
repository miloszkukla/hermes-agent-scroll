using System.Threading.Channels;
using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string LocalPlanUnavailable = "Use /plan or /init in a private local project chat. This GGUF chat has no project tools.";
    private const string LocalBackgroundUnavailable = "This GGUF chat has one serving slot. Background jobs and reviews are unavailable.";
    private const string LocalComposeUnavailable = "External prompt editors are unavailable in this GGUF chat.";

    private string? LocalQueueCommand(string line, bool held, bool active, out bool stop)
    {
        stop = false;
        try
        {
            var command = QueueCommand.Parse(line);
            GuardWriteControl(command.Text);
            switch (command.Action)
            {
                case QueueAction.Add when !active && !held:
                    return command.Text;
                case QueueAction.Add when held:
                    diagnostics.WriteLine("A local draft is on hold. Use /draft first. Nothing was sent.");
                    break;
                case QueueAction.Stop:
                    stop = active;
                    if (!active) diagnostics.WriteLine("No active turn to stop.");
                    break;
                case QueueAction.List when !active:
                    diagnostics.WriteLine(held ? "One held local message. Use /draft after resuming." : "No local messages queued.");
                    break;
                default:
                    diagnostics.WriteLine("This model has one serving slot. Use /q TEXT while idle or /stop during a reply. No message was sent.");
                    break;
            }
        }
        catch (ArgumentException ex) { diagnostics.WriteLine(SafeError(ex)); }
        return null;
    }

    private async Task<string> LocalModelTurnAsync(LocalModelSession local, string text, TurnCallbacks callbacks,
        Action stopped, CancellationToken token)
    {
        var options = callbacks with { Approve = null, Ask = null, OfferFallbacks = false };
        if (_editor is not { } editor)
            return (await local.SendAsync(text, options, token)).Content;

        var events = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
        void Post(Action publish) => events.Writer.TryWrite(publish);
        options = options with
        {
            Committed = row => Post(() => callbacks.Committed?.Invoke(row)),
            Delta = value => Post(() => callbacks.Delta?.Invoke(value)),
            Warning = value => Post(() => callbacks.Warning?.Invoke(value)),
            Usage = value => Post(() => callbacks.Usage?.Invoke(value))
        };
        var running = local.SendAsync(text, options, token);
        Task<bool>? readable = null;
        try
        {
            while (!running.IsCompleted && !token.IsCancellationRequested)
            {
                while (events.Reader.TryRead(out var publish)) publish();
                readable ??= events.Reader.WaitToReadAsync(token).AsTask();
                var key = editor.PendingKey;
                var ready = await Task.WhenAny(running, readable, key);
                if (ready == readable) { await readable; readable = null; }
                else if (ready == key)
                {
                    if (IdleKey(await key))
                    {
                        await editor.NextKeyAsync(token);
                        diagnostics.WriteLine(IdleCommandHint);
                        continue;
                    }
                    if ((await key).KeyChar != '/')
                    {
                        // This belongs to the next prompt. Leave the key in the editor and keep streaming.
                        await Task.WhenAny(running, readable);
                        continue;
                    }
                    await editor.NextKeyAsync(token);
                    var line = await editor.ReadAsync(token, "local", "/");
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string command = SplitCommand(line).Command;
                    if (WriteControlReason(line) is { } refusal)
                    {
                        diagnostics.WriteLine(refusal);
                        continue;
                    }
                    if (IdleCommand(command))
                    {
                        diagnostics.WriteLine(IdleCommandHint);
                        continue;
                    }
                    if (BackgroundCommand.IsCommand(command))
                    {
                        diagnostics.WriteLine(LocalBackgroundUnavailable);
                        continue;
                    }
                    if (command is "/prompt" or "/compose")
                    {
                        diagnostics.WriteLine(LocalComposeUnavailable);
                        continue;
                    }
                    if (command is "/save" or "/diff" || IsSessionCommand(command))
                    {
                        diagnostics.WriteLine("Command unavailable in local chat. Use /status or /stop.");
                        continue;
                    }
                    if (command is "/plan" or "/init")
                    {
                        diagnostics.WriteLine(LocalPlanUnavailable);
                        continue;
                    }
                    LocalQueueCommand(line, false, active: true, out bool stop);
                    if (stop && !running.IsCompleted && Interrupt()) stopped();
                }
            }
            return (await running).Content;
        }
        finally
        {
            if (!running.IsCompleted)
            {
                try { await running; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            events.Writer.TryComplete();
            while (events.Reader.TryRead(out var publish)) publish();
        }
    }
}
