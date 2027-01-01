using System.Globalization;
using System.Text;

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

    internal void SaveDraft(string text) => _draft = text;

    internal async Task<string?> ReadAsync(CancellationToken token, string purpose = "you", string? seed = null)
    {
        token.ThrowIfCancellationRequested();
        var buffer = new PromptBuffer(purpose == "you" ? _history : [],
            purpose == "you" ? commands : purpose == "add" ? ["/steer"] : []);
        if (purpose == "you")
        {
            seed = _draft;
            _draft = "";
        }
        if (!string.IsNullOrEmpty(seed))
            buffer.Load(seed);
        _ = PendingKey;
        Frame? previous = null;
        while (true)
        {
            var frame = Layout(buffer.Text, buffer.Cursor, Console.WindowWidth, Console.WindowHeight, purpose);
            Draw(previous, frame, false);
            previous = frame;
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
                // Some Unix terminals encode Alt+Enter as two adjacent keys, ESC then CR.
                if (key.Key == ConsoleKey.Escape && Console.KeyAvailable)
                {
                    var following = Console.ReadKey(intercept: true);
                    if (following.Key == ConsoleKey.Enter || following.KeyChar is '\r' or '\n')
                        key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, true, false);
                    else
                    {
                        buffer.Handle(key);
                        key = following;
                    }
                }
                action = buffer.Handle(key);
                if (action != EditorAction.Continue)
                    break;
            }
            if (action == EditorAction.Continue)
                continue;
            Draw(previous, Layout(buffer.Text, buffer.Text.Length, Console.WindowWidth, Console.WindowHeight, purpose), true);
            if (action == EditorAction.End)
                return null;
            if (purpose == "you" && !string.IsNullOrWhiteSpace(buffer.Text) && _history.LastOrDefault() != buffer.Text)
            {
                if (_history.Count >= 100)
                    _history.RemoveAt(0);
                _history.Add(buffer.Text);
            }
            return buffer.Text;
        }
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
        int position = 6, row = 0, column = 6;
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
            int size = newline ? 0 : Cells(item);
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
                line.Append(item);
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
