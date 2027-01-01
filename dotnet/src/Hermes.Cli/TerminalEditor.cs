using System.Globalization;
using System.Text;
using Hermes.Application;

namespace Hermes.Cli;

/// <summary>Interactive terminal input only. Protocol streams, redirected input and approval prompts bypass history.</summary>
internal sealed class TerminalEditor(TextWriter terminal, IReadOnlyList<string> commands)
{
    internal sealed record Frame(string[] Lines, int Row, int Column);
    private readonly List<string> _history = [];
    private Task<ConsoleKeyInfo>? _pending;

    internal static bool Supported =>
        !Console.IsInputRedirected && !Console.IsErrorRedirected &&
        !string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);

    private string _draft = "";
    private bool _steeringDraft;
    internal TerminalSideQuestions? Questions { get; init; }
    internal bool RestoredSteering { get; private set; }
    internal Task<ConsoleKeyInfo> PendingKey => _pending ??= Task.Run(() => Console.ReadKey(intercept: true));

    internal async Task<ConsoleKeyInfo> NextKeyAsync(CancellationToken token)
    {
        var key = await PendingKey.WaitAsync(token);
        _pending = null;
        return key;
    }

    internal void DiscardTypeahead()
    {
        if (_pending is { IsCompletedSuccessfully: true })
            _pending = null;
        while (_pending == null && Console.KeyAvailable)
            Console.ReadKey(intercept: true);
    }

    internal void SaveDraft(string text, bool steering = false)
    {
        _draft = text;
        _steeringDraft = steering;
    }

    internal async Task<string?> ReadAsync(CancellationToken token, string purpose = "you", string? seed = null,
        ReferenceCompletion? suggest = null, bool rewind = false)
    {
        token.ThrowIfCancellationRequested();
        var buffer = new PromptBuffer(purpose == "you" ? _history : [],
            purpose == "you" ? commands : purpose == "add"
                ? ["/steer", "/s", "/queue", "/q", "/stop", "/pause", "/agents", "/tasks", "/btw", "/bg", "/background", "/review"] :
            purpose == "command" ? ["/agents", "/tasks", "/btw", "/steer", "/s", "/queue", "/q", "/stop", "/bg", "/background", "/review"] :
            purpose == "local" ? ["/stop"] : []);
        if (purpose == "you")
        {
            seed = _draft;
            RestoredSteering = _steeringDraft;
            if (RestoredSteering) rewind = false;
            if (RestoredSteering) suggest = null;
            _steeringDraft = false;
            _draft = "";
        }
        if (!string.IsNullOrEmpty(seed))
            buffer.Load(seed);
        _ = PendingKey;
        Frame? previous = null;
        bool primed = false;
        while (true)
        {
            var frame = Layout(buffer.Text, buffer.Cursor, Console.WindowWidth, Console.WindowHeight, purpose);
            Draw(previous, frame, false);
            previous = frame;
            if (purpose == "you" && Questions?.Ready is { } side &&
                await Task.WhenAny(side, PendingKey).WaitAsync(token) == side)
            {
                // Clear the visible lines only. The draft, selection and pending key remain in the editor.
                Draw(previous, new Frame([""], 0, 0), true);
                previous = null;
                Questions.PublishReady();
                continue;
            }
            var action = EditorAction.Continue;
            for (int batch = 0; batch < 256; batch++)
            {
                token.ThrowIfCancellationRequested();
                ConsoleKeyInfo key;
                if (batch == 0)
                    key = await NextKeyAsync(token);
                else if (Console.KeyAvailable)
                    key = Console.ReadKey(intercept: true);
                else
                    break;
                if (key.Key == ConsoleKey.Escape && purpose is "edit" or "pick" or "command" or "local")
                {
                    DiscardTypeahead();
                    buffer.Load("");
                    action = EditorAction.Submit;
                    break;
                }
                // Some Unix terminals encode Alt+Enter as two adjacent keys, ESC then CR.
                if (key.Key == ConsoleKey.Escape && Console.KeyAvailable)
                {
                    var following = Console.ReadKey(intercept: true);
                    if (following.Key == ConsoleKey.Enter || following.KeyChar is '\r' or '\n')
                        key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, true, false);
                    else
                    {
                        primed = rewind && buffer.Text.Length == 0;
                        buffer.Handle(key);
                        key = following;
                    }
                }
                if (rewind && key.Key == ConsoleKey.Escape && buffer.Text.Length == 0)
                {
                    if (primed || key.Modifiers.HasFlag(ConsoleModifiers.Alt))
                    {
                        buffer.Load("/rewind");
                        action = EditorAction.Submit;
                        break;
                    }
                    primed = true;
                    continue;
                }
                primed = false;
                if (purpose is "you" or "edit" && key.Key == ConsoleKey.Tab && suggest != null &&
                    await buffer.CompleteReferenceAsync(suggest, key.Modifiers.HasFlag(ConsoleModifiers.Shift), token))
                    continue;
                action = buffer.Handle(key);
                if (action != EditorAction.Continue)
                    break;
            }
            if (action == EditorAction.Continue)
                continue;
            Draw(previous, Layout(buffer.Text, buffer.Text.Length, Console.WindowWidth, Console.WindowHeight, purpose), true);
            if (action == EditorAction.End)
                return null;
            if (purpose == "you" && !string.IsNullOrWhiteSpace(buffer.Text) && _history.LastOrDefault() != buffer.Text &&
                !IsPrivateCommand(buffer.Text))
            {
                if (_history.Count >= 100)
                    _history.RemoveAt(0);
                _history.Add(buffer.Text);
            }
            return buffer.Text;
        }
    }

    internal static bool IsPrivateCommand(string line)
    {
        var text = line.AsSpan().TrimStart();
        if (text.IsEmpty || text[0] != '/') return false;
        int length = 1;
        while (length < text.Length && !char.IsWhiteSpace(text[length])) length++;
        string command = text[..length].ToString().ToLowerInvariant();
        return command is "/btw" or "/plan" or "/init" || BackgroundCommand.IsCommand(command);
    }

    private void Draw(Frame? previous, Frame current, bool submit)
    {
        var output = new StringBuilder("\r");
        if (previous is { Row: > 0 })
            output.Append("\u001b[").Append(previous.Row).Append('A');
        int rows = Math.Max(previous?.Lines.Length ?? 0, current.Lines.Length);
        for (int line = 0; line < rows; line++)
        {
            if (line > 0)
                output.Append("\r\n");
            output.Append("\u001b[2K");
            if (line < current.Lines.Length)
                output.Append(current.Lines[line]);
        }
        output.Append('\r');
        int up = rows - current.Row - 1;
        if (up > 0)
            output.Append("\u001b[").Append(up).Append('A');
        if (submit)
            output.Append("\r\n");
        else if (current.Column > 0)
            output.Append("\u001b[").Append(current.Column).Append('C');
        terminal.Write(output);
        terminal.Flush();
    }

    internal static Frame Layout(string text, int cursor, int width, int height, string purpose = "you")
    {
        int columns = Math.Max(10, (width > 0 ? width : 80) - 1);
        int available = Math.Max(1, (height > 0 ? height : 24) - 1);
        var lines = new List<string>();
        var line = new StringBuilder(purpose).Append(" › ");
        int position = line.Length, row = 0, column = position;
        void Break(bool explicitLine)
        {
            lines.Add(line.ToString());
            line.Clear().Append(explicitLine ? "  … › " : "      ");
            position = 6;
        }

        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            string item = elements.GetTextElement();
            bool newline = item == "\n";
            int size = newline ? 0 : item == "\t" ? 4 : Cells(item);
            if (position + size > columns)
                Break(false);
            if (elements.ElementIndex == cursor)
            {
                row = lines.Count;
                column = position;
            }
            if (newline)
                Break(true);
            else
            {
                line.Append(item == "\t" ? "    " : item);
                position += size;
            }
        }
        if (cursor >= text.Length)
        {
            row = lines.Count;
            column = position;
        }
        lines.Add(line.ToString());
        int top = Math.Clamp(row - available / 2, 0, Math.Max(0, lines.Count - available));
        return new(lines.Skip(top).Take(available).ToArray(), row - top, column);
    }

    private static int Cells(string grapheme)
    {
        var first = grapheme.EnumerateRunes().First();
        if (Rune.GetUnicodeCategory(first) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;
        if (grapheme.Contains('\uFE0F'))
            return 2;
        return first.Value switch
        {
            >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or
            >= 0xF900 and <= 0xFAFF or >= 0xFE10 and <= 0xFE6F or >= 0xFF01 and <= 0xFF60 or
            >= 0xFFE0 and <= 0xFFE6 or >= 0x1F1E6 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD => 2,
            _ => 1
        };
    }
}
