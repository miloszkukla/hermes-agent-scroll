using System.Text;
using System.Threading.Channels;
using Hermes.Application;

namespace Hermes.Cli;

// Only the foreground terminal draws. The pipe feeds a single replaceable snapshot, never a transcript.
internal sealed class TerminalLiveScreen(TerminalEditor editor, TextWriter terminal)
{
    private const string Clear = "\u001b[H\u001b[2J";
    private const string Leave = "Esc or /live stop to leave";
    private const string Unavailable = "View unavailable. Check the chat and use a fresh invitation.";

    private void Paint(string text)
    {
        terminal.Write(Clear);
        terminal.Write(text);
        terminal.Flush();
    }

    private void Enter()
    {
        editor.DiscardTypeahead();
        terminal.Write("\u001b[?1049h\u001b[?25l");
    }

    private void Exit()
    {
        terminal.Write(Clear + "\u001b[?25h\u001b[?1049l");
        terminal.Flush();
        editor.DiscardTypeahead();
    }

    private static bool Escape(TerminalInput key) => key.Key == ConsoleKey.Escape ||
        key.Key is ConsoleKey.C or ConsoleKey.D && key.Modifiers.HasFlag(ConsoleModifiers.Control);

    internal async Task<bool> InviteAsync(string scope, LiveReplyShare share, CancellationToken token)
    {
        Enter();
        try
        {
            Paint($"Private invitation • {scope}\n" +
                $"Use /live watch in that chat by {share.ExpiresAt.LocalDateTime:T}. Never paste this in a message.\n\n" +
                share.Invitation + "\n\nEnter hides this invitation and arms one reply. Esc revokes it.");
            while (!share.Closed)
            {
                TimeSpan wait = share.ExpiresAt - DateTimeOffset.UtcNow;
                if (wait <= TimeSpan.Zero) return false;
                try { await editor.PendingKey.WaitAsync(wait, token); }
                catch (TimeoutException) { return false; }
                var input = await editor.NextKeyAsync(token);
                if (input.Paste != null) editor.DiscardTypeahead();
                else if (Escape(input)) return false;
                else if (input.Key == ConsoleKey.Enter) return !share.Closed;
            }
            return false;
        }
        finally { Exit(); }
    }

    private async Task<string?> InvitationAsync(string scope, CancellationToken token)
    {
        var buffer = new StringBuilder(LivePipe.InvitationLength);
        string hint = "Paste the complete invitation here. Press Enter separately to connect.";
        while (true)
        {
            Paint($"Read-only live view • {scope}\n{hint}\nEsc cancels.\n\nInvitation › " + new string('•', buffer.Length));
            var input = await editor.NextKeyAsync(token);
            if (Escape(input)) return null;
            if (input.Paste is { } paste)
            {
                // Never accept a command, extra line or the trailing Enter from a paste.
                editor.DiscardTypeahead();
                buffer.Clear();
                if (LivePipe.ValidInvitation(paste)) buffer.Append(paste);
                hint = buffer.Length == 0 ? "Invalid invitation. Paste only the complete code." : "Press Enter to connect.";
                continue;
            }
            if (input.Key == ConsoleKey.Enter)
            {
                if (LivePipe.ValidInvitation(buffer.ToString()))
                {
                    editor.DiscardTypeahead();
                    return buffer.ToString();
                }
                hint = "Invalid invitation. Paste only the complete code.";
                buffer.Clear();
            }
            else if (input.Key == ConsoleKey.Backspace && buffer.Length > 0) buffer.Length--;
            else if (!char.IsControl(input.KeyChar))
            {
                if (buffer.Length == LivePipe.InvitationLength)
                {
                    editor.DiscardTypeahead();
                    buffer.Clear();
                    hint = "Invalid invitation. Paste only the complete code.";
                    continue;
                }
                buffer.Append(input.KeyChar);
                if (buffer.Length == LivePipe.InvitationLength)
                {
                    // A terminal without bracketed paste can deliver an entire line as ordinary keys.
                    editor.DiscardTypeahead();
                    hint = "Press Enter to connect.";
                }
            }
        }
    }

    internal async Task WatchAsync(string scope,
        Func<string, Action<LiveReplyFrame>, CancellationToken, Task> observe, string[] secrets, CancellationToken token)
    {
        Enter();
        try
        {
            if (await InvitationAsync(scope, token) is not { } invitation) return;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = new LivePreview();
            string title = $"Read-only live view • {scope}\n{Leave}\n\n";
            Paint(title + "Connecting…");
            Task? watching = null;
            try
            {
                watching = observe(invitation, pending.Accept, stop.Token);
                Task<bool>? readable = null;
                string command = "";
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var key = editor.PendingKey;
                    readable ??= pending.Frames.WaitToReadAsync(stop.Token).AsTask();
                    var ready = await Task.WhenAny(key, watching, readable).WaitAsync(token);
                    if (ready == key)
                    {
                        if (LeaveRequested(await editor.NextKeyAsync(token), ref command)) return;
                    }
                    else if (ready == watching)
                    {
                        await watching;
                        break;
                    }
                    else
                    {
                        readable = null;
                        if (pending.Frames.TryRead(out var frame))
                            Paint(title + LivePreview.Body(frame, secrets, Console.WindowWidth, Console.WindowHeight));
                    }
                }
                Paint(title + "Live view ended. Reopen saved history after leaving.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                Paint(title + Unavailable);
            }
            finally
            {
                await stop.CancelAsync();
                if (watching != null)
                {
                    try { await watching; }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { }
                }
            }
            // An owner disconnect must never return keys being typed by a viewer to the send prompt.
            string leave = "";
            while (!LeaveRequested(await editor.NextKeyAsync(token), ref leave)) { }
        }
        finally { Exit(); }
    }

    private bool LeaveRequested(TerminalInput input, ref string command)
    {
        if (Escape(input)) return true;
        if (input.Paste != null)
        {
            editor.DiscardTypeahead();
            command = "";
        }
        else if (input.Key == ConsoleKey.Enter)
        {
            if (command == "/live stop") return true;
            command = "";
        }
        else if (command == "!") return false;
        else if (input.Key == ConsoleKey.Backspace && command.Length != 0) command = command[..^1];
        else if ("/live stop".StartsWith(command + input.KeyChar, StringComparison.Ordinal))
            command += input.KeyChar;
        else command = "!";
        return false;
    }
}

internal sealed class LivePreview
{
    private readonly Lock _gate = new();
    private readonly Channel<LiveReplyFrame> _pending = Channel.CreateBounded<LiveReplyFrame>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private long _revision = -1;
    private long _anchor;

    internal ChannelReader<LiveReplyFrame> Frames => _pending.Reader;

    internal void Accept(LiveReplyFrame frame)
    {
        lock (_gate)
        {
            if (frame.Revision <= _revision || frame.BaseSequence < _anchor ||
                frame.BaseSequence == 0 && frame.Text.Length != 0) return;
            _revision = frame.Revision;
            _anchor = frame.BaseSequence;
            _pending.Writer.TryWrite(frame);
        }
    }

    internal static string Body(LiveReplyFrame frame, string[] secrets, int width, int height)
    {
        if (frame.Text.Length == 0) return "Connected • waiting for visible reply text.";
        if (CliApplication.HasLiveInvitation(frame.Text) || Encoding.UTF8.GetByteCount(frame.Text) > LivePipe.MaxTextBytes)
            return "Preview hidden.";
        string safe = TerminalText.Visible(frame.Text, secrets, LivePipe.MaxTextBytes, multiline: true);
        int rows = Math.Max(2, (height > 0 ? height : 24) - 6);
        return string.Join('\n', TerminalEditor.Layout(safe, safe.Length, width, rows, "AI ").Lines);
    }
}
