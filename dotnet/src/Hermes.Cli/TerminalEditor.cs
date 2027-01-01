using System.Globalization;
using System.Text;
using Hermes.Application;

namespace Hermes.Cli;

/// <summary>Interactive terminal input only. Protocol streams, redirected input and approval prompts bypass history.</summary>
internal sealed class TerminalEditor(TextWriter terminal, IReadOnlyList<string> commands, TerminalPaste? keys = null) : IDisposable
{
    internal sealed record Frame(string[] Lines, int Row, int Column)
    {
        internal bool HasStatus { get; init; }
        internal int PromptLength { get; init; }
        internal int? PaletteSelection { get; init; }
    }
    private readonly List<string> _history = [];
    private readonly TerminalPaste _keys = keys ?? new(() => Console.ReadKey(intercept: true), () => Console.KeyAvailable);
    private Task<TerminalInput>? _pending;
    private bool _bracketed;

    internal static bool Supported =>
        !Console.IsInputRedirected && !Console.IsErrorRedirected &&
        !string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);

    private string _draft = "";
    private bool _steeringDraft;
    internal TerminalSideQuestions? Questions { get; init; }
    internal TerminalStatus? Status { get; set; }
    internal TerminalSkinStyle? Skin { get; set; }
    internal Func<IReadOnlyList<TerminalCommand>>? PaletteEntries { get; init; }
    internal string? PaletteRequest { get; set; }
    internal IReadOnlyList<string> BundleShortcuts { get; set; } = [];
    internal Func<string, bool>? BundleInput { get; init; }
    internal bool HasDraft => _draft.Length != 0;
    internal bool RestoredSteering { get; private set; }
    internal bool Recalled { get; private set; }
    internal bool LiteralInput { get; private set; }
    internal TerminalPaste ReviewKeys => _pending == null ? _keys :
        throw new InvalidOperationException("Finish the current terminal input before opening a review.");
    internal Task<TerminalInput> PendingKey => _pending ??= Task.Run(_keys.Read);

    internal void Redraw()
    {
        terminal.Write("\u001b[2J\u001b[H");
        terminal.Flush();
    }

    internal void EnableBracketedPaste()
    {
        if (_bracketed) return;
        _bracketed = true;
        terminal.Write("\u001b[?2004h");
        terminal.Flush();
    }

    public void Dispose()
    {
        if (!_bracketed) return;
        _bracketed = false;
        terminal.Write("\u001b[?2004l");
        terminal.Flush();
    }

    internal async Task<TerminalInput> NextKeyAsync(CancellationToken token)
    {
        var key = await PendingKey.WaitAsync(token);
        _pending = null;
        return key;
    }

    internal void DiscardTypeahead()
    {
        if (_pending is { IsCompletedSuccessfully: true })
            _pending = null;
        if (_pending == null) _keys.DiscardAvailable();
    }

    internal void SaveDraft(string text, bool steering = false)
    {
        _draft = text;
        _steeringDraft = steering;
    }

    internal void StagePaste(string text)
    {
        DiscardTypeahead();
        if (CliApplication.IsGoalInput(text))
        {
            terminal.WriteLine(CliApplication.GoalContractRefusal);
            return;
        }
        if (CliApplication.HasLiveInvitation(text))
        {
            terminal.WriteLine(CliApplication.InvitationRefusal);
            return;
        }
        if (_draft.Length != 0 || text.Length == 0)
        {
            terminal.WriteLine("\nPaste ignored. Check the existing draft, size and control characters.");
            return;
        }
        SaveDraft(text, steering: true);
        terminal.WriteLine("\nPaste held for the next prompt as message text. Review before sending.");
    }

    internal async Task<string?> ReadAsync(CancellationToken token, string purpose = "you", string? seed = null,
        ReferenceCompletion? suggest = null, bool rewind = false, bool history = true, string? speed = null)
    {
        token.ThrowIfCancellationRequested();
        var buffer = new PromptBuffer(purpose == "you" && history ? _history : [],
            purpose == "you" ? commands.Concat(BundleShortcuts).Distinct().ToArray() : purpose == "add"
                ? ["/steer", "/s", "/queue", "/q", "/stop", "/pause", "/agents", "/tasks", "/btw", "/bg", "/background", "/review", "/live", "/browser", "/verbose", "/busy"] :
            purpose == "command" ? ["/agents", "/tasks", "/btw", "/steer", "/s", "/queue", "/q", "/stop", "/bg", "/background", "/review"] :
            purpose == "local" ? ["/stop"] : []);
        if (purpose == "you")
        {
            seed = _draft;
            LiteralInput = _draft.Length != 0;
            RestoredSteering = _steeringDraft;
            if (RestoredSteering) rewind = false;
            if (RestoredSteering) suggest = null;
            _steeringDraft = false;
            _draft = "";
        }
        if (!string.IsNullOrEmpty(seed))
            buffer.Load(seed);
        TerminalPalette? palette = null;
        if (purpose == "you" && PaletteRequest is { } query)
        {
            PaletteRequest = null;
            if (!LiteralInput && !RestoredSteering && PaletteEntries != null)
                palette = new(PaletteEntries(), query, browse: false);
        }
        _ = PendingKey;
        Frame? previous = null;
        bool primed = false;
        while (true)
        {
            int width = Console.WindowWidth, height = Console.WindowHeight;
            var frame = palette?.Layout(width, height) ??
                Layout(buffer.Text, buffer.Cursor, width, height, purpose, Status, speed);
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
                TerminalInput input;
                if (batch == 0)
                    input = await NextKeyAsync(token);
                else if (!_keys.TryRead(out input)) break;
                if (input.Paste is { } paste)
                {
                    // Enter after the terminator must be a fresh keystroke. Never answer a question with a paste.
                    DiscardTypeahead();
                    Draw(previous, new Frame([""], 0, 0), true);
                    previous = null;
                    if (CliApplication.HasLiveInvitation(paste))
                    {
                        if (purpose == "ask") buffer.Load("");
                        terminal.WriteLine(CliApplication.InvitationRefusal);
                    }
                    else if (CliApplication.IsGoalInput(paste))
                        terminal.WriteLine(CliApplication.GoalContractRefusal);
                    else if (palette != null || purpose is not ("you" or "edit") || !buffer.Paste(paste))
                    {
                        if (purpose == "ask") buffer.Load("");
                        terminal.WriteLine("Paste ignored. Use ordinary text in the message editor only.");
                    }
                    else
                    {
                        if (purpose == "you") LiteralInput = true;
                        terminal.WriteLine("Pasted message text. Review, then Enter to send literally or Esc to clear.");
                    }
                    break;
                }
                var key = input.KeyInfo;
                if (purpose == "you" && key.Key == ConsoleKey.L && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    Redraw();
                    previous = null;
                    primed = false;
                    break;
                }
                if (palette != null)
                {
                    if (palette.Handle(key, out string? selected)) continue;
                    // Closing a picker never authorizes buffered input to submit the staged text.
                    DiscardTypeahead();
                    palette = null;
                    if (selected != null) buffer.Load(selected);
                    break;
                }
                if (key.Key == ConsoleKey.P && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (purpose != "you" || LiteralInput || RestoredSteering || PaletteEntries == null) continue;
                    primed = false;
                    palette = new(PaletteEntries(), "", browse: buffer.Text.Length > 0);
                    break;
                }
                if (key.Key == ConsoleKey.Escape && purpose is "edit" or "pick" or "command" or "local" or "busy")
                {
                    DiscardTypeahead();
                    buffer.Load("");
                    action = EditorAction.Submit;
                    break;
                }
                // Some Unix terminals encode Alt+Enter as two adjacent keys, ESC then CR.
                if (key.Key == ConsoleKey.Escape && _keys.TryFollowingEscape(out var following))
                {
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
                if (purpose == "you" && buffer.Text.Length == 0) LiteralInput = false;
                if (action != EditorAction.Continue)
                    break;
            }
            if (action == EditorAction.Continue)
                continue;
            Draw(previous, Layout(buffer.Text, buffer.Text.Length, Console.WindowWidth, Console.WindowHeight, purpose, speed: speed), true);
            if (action == EditorAction.End)
                return null;
            if (CliApplication.HasLiveInvitation(buffer.Text))
            {
                DiscardTypeahead();
                terminal.WriteLine(CliApplication.InvitationRefusal);
                buffer.Load("");
                previous = null;
                continue;
            }
            if (purpose == "you") Recalled = buffer.Recalled;
            if (purpose == "you" && !LiteralInput && !string.IsNullOrWhiteSpace(buffer.Text) && _history.LastOrDefault() != buffer.Text &&
                !IsPrivateCommand(buffer.Text) && BundleInput?.Invoke(buffer.Text) != true)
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
        if (CliApplication.HasLiveInvitation(line)) return true;
        var text = line.AsSpan().TrimStart();
        if (text.IsEmpty || text[0] != '/') return false;
        int length = 1;
        while (length < text.Length && !char.IsWhiteSpace(text[length])) length++;
        string command = text[..length].ToString().ToLowerInvariant();
        return command is "/btw" or "/plan" or "/init" or "/prompt" or "/compose" or "/save" or "/palette" or "/help" or "/?" ||
            BackgroundCommand.IsCommand(command) || CliApplication.DisplayCommand(command) ||
            CliApplication.IsSessionCommand(command) || CliApplication.IsWriteControl(line) || CommandHelp.Retired(line);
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
            if (line >= current.Lines.Length) continue;
            if (Skin == null) output.Append(current.Lines[line]);
            else Skin.Append(output, current, line);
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

    internal static Frame Layout(string text, int cursor, int width, int height, string purpose = "you",
        TerminalStatus? status = null, string? speed = null)
    {
        if (CliApplication.HasLiveInvitation(text)) return new(["[live invitation hidden]"], 0, 0);
        int columns = Math.Max(1, (width > 0 ? width : 80) - 1);
        int available = Math.Max(1, (height > 0 ? height : 24) - 1);
        bool main = purpose == "you";
        string? bar = main ? status?.Render(width, height) : null;
        if (bar != null) available--;
        if (purpose == "you" && speed != null) purpose = $"[{speed}] you";
        var lines = new List<string>();
        var line = new StringBuilder(columns >= purpose.Length + 7 ? purpose + " › " : columns >= 4 ? "› " : "");
        int prefix = main ? line.Length : 0;
        int position = line.Length, row = 0, column = position;
        void Break(bool explicitLine)
        {
            lines.Add(line.ToString());
            line.Clear();
            if (columns >= 10) line.Append(explicitLine ? "  … › " : "      ");
            position = line.Length;
        }

        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            string item = elements.GetTextElement();
            bool newline = item == "\n";
            int size = newline ? 0 : item == "\t" ? 4 : Cells(item);
            if (position > 0 && position + size > columns)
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
                line.Append(item == "\t" ? new string(' ', Math.Min(4, columns)) : size > columns ? "…" : item);
                position += Math.Min(size, columns);
            }
        }
        if (cursor >= text.Length)
        {
            row = lines.Count;
            column = position;
        }
        lines.Add(line.ToString());
        int top = Math.Clamp(row - available / 2, 0, Math.Max(0, lines.Count - available));
        var visible = lines.Skip(top).Take(available);
        return new(bar == null ? visible.ToArray() : [bar, .. visible], row - top + (bar == null ? 0 : 1), column)
            { HasStatus = bar != null, PromptLength = top == 0 ? prefix : 0 };
    }

    internal static int Cells(string grapheme)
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
