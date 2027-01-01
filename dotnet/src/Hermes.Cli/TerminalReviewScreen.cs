using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hermes.Application;

namespace Hermes.Cli;

internal interface ITerminalReviewFixture
{
    bool Foreground { get; }
    (int Width, int Height) Size { get; }
}

internal abstract class TerminalReviewScreen(TextWriter terminal, TerminalPaste keys, ITerminalReviewFixture? fixture,
    CancellationToken lifetime, string title, string prefix, string sizeHelp)
{
    private const string Clear = "\u001b[H\u001b[2J";
    private readonly Lock _gate = new();
    private readonly HashSet<string> _challenges = [];
    private (int Width, int Height)? _review;
    protected TextWriter Terminal => terminal;
    protected TerminalPaste Keys => keys;
    protected Lock Gate => _gate;
    protected bool Unavailable => lifetime.IsCancellationRequested || _review != null;

    [DllImport("libc", EntryPoint = "tcgetpgrp")]
    private static extern int TerminalGroup(int descriptor);

    [DllImport("libc", EntryPoint = "getpgrp")]
    private static extern int ProcessGroup();

    [DllImport("kernel32")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32")]
    private static extern IntPtr GetStdHandle(int number);

    [DllImport("kernel32")]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("user32")]
    private static extern IntPtr GetForegroundWindow();

    internal static bool Attended
    {
        get
        {
            if (!TerminalEditor.Supported || Console.IsOutputRedirected) return false;
            if (OperatingSystem.IsWindows())
            {
                var window = GetConsoleWindow();
                // Review pages use cursor and clear sequences on standard error.
                return window != IntPtr.Zero && window == GetForegroundWindow() &&
                    GetConsoleMode(GetStdHandle(-12), out uint mode) && (mode & 4) != 0;
            }
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsFreeBSD()) return false;
            int group = ProcessGroup();
            return group > 0 && TerminalGroup(0) == group && TerminalGroup(1) == group && TerminalGroup(2) == group;
        }
    }

    private (int Width, int Height) Bounds => fixture?.Size ?? (Console.WindowWidth, Console.WindowHeight);

    internal static bool Visible(string value, bool lines = false) =>
        !value.Any(c => char.IsControl(c) && !(lines && c == '\n')) &&
        !value.EnumerateRunes().Contains(Rune.ReplacementChar) && !WorkspaceReferences.HasHiddenControls(value);

    internal void Check()
    {
        lifetime.ThrowIfCancellationRequested();
        lock (_gate)
            if (!(fixture?.Foreground ?? Attended) || _review is { } size && size != Bounds)
                throw new InvalidOperationException();
    }

    internal async Task WatchAsync(CancellationTokenSource owner, Func<bool>? current = null)
    {
        try
        {
            while (true)
            {
                await Task.Delay(100, lifetime);
                Check();
                if (current != null && !current()) throw new InvalidOperationException();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { await owner.CancelAsync(); }
    }

    internal Task<bool> ConfirmAsync(string text, CancellationToken token) => PresentAsync(text, token);

    protected async Task<bool> PresentAsync(string text, CancellationToken token,
        Func<CancellationToken, Task<bool>>? choose = null, int reserve = 6)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        (int Width, int Height) size;
        lock (_gate)
        {
            Check();
            size = Bounds;
            if (_review != null) throw new InvalidOperationException();
            if (size.Width < 72 || size.Height < 14)
            {
                terminal.WriteLine(sizeHelp);
                throw new InvalidOperationException();
            }
            _review = size;
        }
        try
        {
            // Leave the last column unused and reserve enough rows for the header and decision.
            var pages = Lines(text, size.Width - 1).Chunk(size.Height - reserve).ToArray();
            terminal.Write("\u001b[?1049h");
            for (int page = 0; page < pages.Length; page++)
            {
                limit.Token.ThrowIfCancellationRequested();
                Check();
                terminal.Write(Clear);
                terminal.WriteLine($"{title}   Review {page + 1} of {pages.Length}   Ctrl+C cancels");
                foreach (string line in pages[page]) terminal.WriteLine(line);
                terminal.Flush();
                keys.DiscardAvailable();
                bool final = page == pages.Length - 1;
                if (final && choose != null)
                {
                    if (!await choose(limit.Token)) return false;
                    break;
                }
                string challenge;
                do { challenge = (final ? prefix + " " : "NEXT ") + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)); }
                while (!_challenges.Add(challenge));
                string verb = final ? "allow once" : "read the next page";
                terminal.WriteLine($"Type {challenge} to {verb}, or press Enter to decline.");
                terminal.Flush();
                if (!await ReadDecisionAsync(challenge, limit.Token)) return false;
            }
            limit.Token.ThrowIfCancellationRequested();
            Check();
            return true;
        }
        finally
        {
            lock (_gate)
            {
                try
                {
                    if (fixture?.Foreground ?? Attended) keys.DiscardAvailable();
                }
                finally
                {
                    _review = null;
                    terminal.Write(Clear + "\u001b[?1049l");
                    terminal.Flush();
                }
            }
        }
    }

    // Store only whether each key matched. Never echo a mistyped password or token.
    private async Task<bool> ReadDecisionAsync(string expected, CancellationToken token)
    {
        var matched = new bool[expected.Length];
        int length = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Check();
            if (!keys.TryRead(out var key))
            {
                await Task.Delay(25, token);
                continue;
            }
            if (key.Paste != null || key.Key == ConsoleKey.Escape ||
                key.Key is ConsoleKey.C or ConsoleKey.D && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                return false;
            if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n')
                return length == expected.Length && matched.All(result => result);
            if (length > expected.Length) continue;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (length == 0) continue;
                length--;
                terminal.Write("\b \b");
            }
            else
            {
                if (length < expected.Length)
                    matched[length] = key.KeyChar == expected[length] &&
                        (key.Modifiers & (ConsoleModifiers.Alt | ConsoleModifiers.Control)) == 0;
                length++;
                terminal.Write('*');
            }
            terminal.Flush();
        }
    }

    private static IEnumerable<string> Lines(string text, int columns)
    {
        foreach (var line in text.Split('\n'))
        {
            var row = new StringBuilder();
            int used = 0;
            foreach (var rune in line.EnumerateRunes())
            {
                int width = rune.IsAscii ? 1 : 2;
                if (used + width > columns)
                {
                    yield return row.ToString();
                    row.Clear();
                    used = 0;
                }
                row.Append(rune);
                used += width;
            }
            yield return row.ToString();
        }
    }
}
