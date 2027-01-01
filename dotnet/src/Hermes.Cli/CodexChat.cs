using System.Text;
using Hermes.Application;
using Hermes.Context;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string CodexHelp =
        "Fresh Codex chat. Direct text only. Hermes saves a local transcript. No tools, attachments or queue.\n" +
        "Use /help, /stop during a reply or /quit. Stopping a reply ends the thread.";

    private async Task<int> CodexChatAsync(ICodexChat thread, TerminalEditor editor, TerminalPaste keys,
        CodexScreen screen, CancellationToken token)
    {
        diagnostics.WriteLine(CodexHelp);
        while (true)
        {
            screen.Check();
            if (!thread.IsRunning || thread.Completion.IsCompleted) throw new InvalidOperationException();
            editor.DiscardTypeahead();
            using var prompt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = editor.ReadAsync(prompt.Token, "codex", history: false);
            if (await Task.WhenAny(pending, thread.Completion) != pending)
                await prompt.CancelAsync();
            string? line = await pending;
            screen.Check();
            if (!thread.IsRunning || thread.Completion.IsCompleted) throw new InvalidOperationException();
            if (line == null) return 0;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.TrimStart().StartsWith('/'))
            {
                switch (line.Trim().ToLowerInvariant())
                {
                    case "/help": diagnostics.WriteLine(CodexHelp); break;
                    case "/stop": diagnostics.WriteLine("No active turn to stop."); break;
                    case "/quit": return 0;
                    default: diagnostics.WriteLine("Unsupported Codex command. Use /help. Nothing sent."); break;
                }
                continue;
            }
            if (!CodexText(line))
            {
                diagnostics.WriteLine("Use plain text up to 128 KiB without credentials, hidden controls or workspace references. Nothing sent.");
                continue;
            }
            if (!await CodexTurnAsync(thread, line, keys, screen, token)) return 0;
        }
    }

    internal static bool CodexText(string text) => !string.IsNullOrWhiteSpace(text) &&
        text.Length <= 128 * 1024 && Encoding.UTF8.GetByteCount(text) <= 128 * 1024 &&
        !text.TrimStart().StartsWith('/') && !text.EnumerateRunes().Contains(Rune.ReplacementChar) && !WorkspaceReferences.HasHiddenControls(text) &&
        !WorkspaceReferences.HasReferences(text) && !AttachedContext.IsExpanded(text) && !HasLiveInvitation(text) &&
        SecretRedactor.Redact(text) == text;

    private async Task<bool> CodexTurnAsync(ICodexChat thread, string text, TerminalPaste keys,
        CodexScreen screen, CancellationToken token)
    {
        screen.Check();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        keys.DiscardAvailable();
        var running = thread.SendAsync(text, token: stop.Token);
        bool interrupted = false;
        bool partial = false;
        try
        {
            var command = new StringBuilder(5);
            bool other = false;
            while (!running.IsCompleted)
            {
                screen.Check();
                if (thread.Completion.IsCompleted) throw new InvalidOperationException();
                await Task.WhenAny(running, thread.Completion, Task.Delay(35, token));
                // No editor or queued prompts during a turn. Consume only bounded control input.
                for (int count = 0; count < 256 && !running.IsCompleted && keys.TryRead(out var key); count++)
                {
                    if (key.Paste != null)
                    {
                        keys.DiscardAvailable();
                        command.Clear();
                        other = false;
                        diagnostics.WriteLine("Paste ignored. No Codex messages are queued.");
                    }
                    else if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n')
                    {
                        var action = other ? "" : command.ToString().ToLowerInvariant();
                        if (action is "/stop" or "/quit")
                        {
                            interrupted = true;
                            break;
                        }
                        if (action == "/help") diagnostics.WriteLine(CodexHelp);
                        else diagnostics.WriteLine("Reply in progress. No Codex messages are queued. Use /stop to interrupt.");
                        command.Clear();
                        other = false;
                    }
                    else if (key.Key is ConsoleKey.C or ConsoleKey.D && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                    {
                        interrupted = true;
                        break;
                    }
                    else if (key.Key == ConsoleKey.Backspace && command.Length != 0) command.Length--;
                    else if (command.Length < 5 && char.IsAsciiLetter(key.KeyChar) || command.Length == 0 && key.KeyChar == '/')
                        command.Append(key.KeyChar);
                    else other = true;
                }
                if (interrupted) break;
            }
            if (interrupted)
            {
                diagnostics.WriteLine("Stopping the Codex thread. Nothing will be retried.");
                return false;
            }
            partial = other || command.Length != 0;
            var reply = await running;
            screen.Check();
            if (reply.Role != "assistant" || reply.IsError || reply.ToolCalls is { Count: > 0 } ||
                reply.Attachments is { Count: > 0 } || string.IsNullOrWhiteSpace(reply.Content))
                throw new InvalidOperationException();
            output.WriteLine(TerminalText.Visible(reply.Content, [], 128 * 1024, multiline: true));
            output.Flush();
        }
        finally
        {
            if (!running.IsCompleted || interrupted)
            {
                await stop.CancelAsync();
                try { await running.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
        }
        if (partial)
        {
            // Discard the tail of a line begun before the answer. It is never a new message.
            diagnostics.WriteLine("Input during the reply was ignored. Press Enter to continue.");
            while (true)
            {
                screen.Check();
                if (thread.Completion.IsCompleted) throw new InvalidOperationException();
                if (!keys.TryRead(out var key)) await Task.Delay(35, token);
                else if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n') break;
            }
        }
        return true;
    }
}
