using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hermes.Application;
using Hermes.Codex;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Cli;

// All one-time decisions belong to this operation and its current foreground terminal.
internal sealed class CodexScreen(TextWriter terminal, TerminalEditor editor, ICodexTerminalFixture? fixture,
    CodexOperation operation, CancellationToken lifetime) : IDisposable
{
    private enum State { New, Asking, Declined, Accepted, DeviceShown, Closed }
    private const string DeviceUrl = "https://auth.openai.com/codex/device";
    private const string Clear = "\u001b[H\u001b[2J";
    private readonly Lock _gate = new();
    private State _state;
    private bool _visible;
    private (int Width, int Height) _size;

    [DllImport("libc", EntryPoint = "tcgetpgrp")]
    private static extern int TerminalGroup(int descriptor);

    [DllImport("libc", EntryPoint = "getpgrp")]
    private static extern int ProcessGroup();

    internal static bool Attended
    {
        get
        {
            if (!OperatingSystem.IsLinux() || !TerminalEditor.Supported || Console.IsOutputRedirected) return false;
            int group = ProcessGroup();
            return group > 0 && TerminalGroup(0) == group && TerminalGroup(1) == group && TerminalGroup(2) == group;
        }
    }

    private (int Width, int Height) Size => fixture == null ? (Console.WindowWidth, Console.WindowHeight) : (160, 60);

    internal void Check()
    {
        lifetime.ThrowIfCancellationRequested();
        lock (_gate)
            if (!(fixture?.Foreground ?? Attended) || _visible && _size != Size)
                throw new InvalidOperationException();
    }

    internal async Task WatchAsync(CancellationTokenSource owner)
    {
        try
        {
            while (true)
            {
                await Task.Delay(100, lifetime);
                Check();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try { await owner.CancelAsync(); }
            finally { Dispose(); }
        }
    }

    internal async Task<bool> ReviewAsync(ApprovalRequest request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        string summary = $"{request.Description}\n\n{request.Details}";
        lock (_gate)
        {
            deadline.Token.ThrowIfCancellationRequested();
            Check();
            if (_state != State.New || request.ToolName != "codex_start" ||
                string.IsNullOrWhiteSpace(request.Description) || string.IsNullOrWhiteSpace(request.Details) ||
                Encoding.UTF8.GetByteCount(request.Details) > 16 * 1024 || summary.EnumerateRunes().Contains(Rune.ReplacementChar) ||
                summary.Any(c => char.IsControl(c) && c != '\n') || WorkspaceReferences.HasHiddenControls(summary) ||
                SecretRedactor.Redact(summary) != summary)
                throw new InvalidOperationException();
            _state = State.Asking;
            Show(summary);
        }
        try
        {
            string challenge = "CODEX " + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
            lock (_gate)
            {
                Check();
                if (!_visible || _state != State.Asking) throw new InvalidOperationException();
                editor.DiscardTypeahead();
                terminal.WriteLine($"Type {challenge} to allow once, or Enter to decline.");
                terminal.Flush();
            }
            string? reply = await editor.ReadAsync(deadline.Token, "ask", history: false);
            lock (_gate)
            {
                deadline.Token.ThrowIfCancellationRequested();
                Check();
                if (_state != State.Asking) throw new InvalidOperationException();
                _state = reply == challenge ? State.Accepted : State.Declined;
                return _state == State.Accepted;
            }
        }
        finally
        {
            lock (_gate) Hide();
        }
    }

    internal Task DisplayAsync(CodexDeviceCode challenge, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            Check();
            if (operation != CodexOperation.Login || _state != State.Accepted || _visible ||
                challenge.VerificationUrl != DeviceUrl || challenge.UserCode is not { Length: 9 } code ||
                code[4] != '-' || !code[..4].All(Allowed) || !code[5..].All(Allowed))
                throw new InvalidOperationException();
            _state = State.DeviceShown;
            editor.DiscardTypeahead();
            Show($"Open {DeviceUrl} in a trusted browser.\n\nEnter this one-time code   {code}\n\n" +
                "Only sign in for your own request. Do not share the code.\nPress Ctrl+C to cancel.");
            return Task.CompletedTask;
        }

        static bool Allowed(char c) => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c);
    }

    internal bool Finish(bool succeeded)
    {
        lock (_gate)
        {
            Check();
            var expected = operation == CodexOperation.Login ? State.DeviceShown : State.Accepted;
            if (_state != (succeeded ? expected : State.Declined)) throw new InvalidOperationException();
            _state = State.Closed;
            Hide();
            if (!succeeded) terminal.WriteLine("Codex action declined.");
            return succeeded;
        }
    }

    private void Show(string text)
    {
        // Keep the entire review and challenge visible. Refuse clipped or resized reviews.
        _size = Size;
        int columns = Math.Max(1, _size.Width - 1);
        int lines = text.Split('\n').Sum(line => 1 + line.Sum(c => char.IsAscii(c) ? 1 : 2) / columns);
        if (_size.Width < 60 || lines + 5 > _size.Height)
        {
            terminal.WriteLine("Enlarge the foreground terminal so the complete Codex review fits, then try again.");
            throw new InvalidOperationException();
        }
        _visible = true;
        terminal.Write("\u001b[?1049h" + Clear);
        terminal.WriteLine(text);
        terminal.Flush();
    }

    private void Hide()
    {
        if (!_visible) return;
        _visible = false;
        try
        {
            // Nothing typed while a private review was visible may become the next prompt.
            if (fixture?.Foreground ?? Attended) editor.DiscardTypeahead();
        }
        finally
        {
            terminal.Write(Clear + "\u001b[?1049l");
            terminal.Flush();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _state = State.Closed;
            Hide();
        }
    }
}
