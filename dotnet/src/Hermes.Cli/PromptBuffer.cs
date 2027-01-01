using System.Globalization;
using Hermes.Application;

namespace Hermes.Cli;

internal enum EditorAction { Continue, Submit, End }
internal delegate Task<IReadOnlyList<WorkspaceReferenceSuggestion>> ReferenceCompletion(
    string text, int cursor, CancellationToken token);

/// <summary>Editing state for one prompt. The terminal owner retains only submitted prompts.</summary>
internal sealed class PromptBuffer(IReadOnlyList<string> history, IReadOnlyList<string> commands)
{
    internal string Text { get; private set; } = "";
    internal int Cursor { get; private set; }
    internal bool Recalled { get; private set; }
    private int _historyIndex = history.Count;
    private string _draft = "";
    private string[]? _completions;
    private IReadOnlyList<WorkspaceReferenceSuggestion>? _references;
    private int _selection;

    internal EditorAction Handle(ConsoleKeyInfo key)
    {
        _references = null;
        bool ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        bool alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        bool shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        if (key.Key != ConsoleKey.Tab)
            _completions = null;
        switch (key.Key)
        {
            case ConsoleKey.C when ctrl:
                return EditorAction.End;
            case ConsoleKey.D when ctrl && Text.Length == 0:
                return EditorAction.End;
            case ConsoleKey.D when ctrl:
            case ConsoleKey.Delete:
                Replace(Cursor, Next(Cursor), "");
                break;
            case ConsoleKey.Enter when shift || alt:
                Insert("\n");
                break;
            case ConsoleKey.J when ctrl:
            case ConsoleKey.Enter:
                // A Unix terminal can translate early Enter input to LF before ReadKey switches to raw mode.
                if (Cursor != Text.Length || !Text.EndsWith('\\'))
                    return EditorAction.Submit;
                Replace(Cursor - 1, Cursor, "\n");
                break;
            case ConsoleKey.Backspace:
                Replace(ctrl || alt ? PreviousWord() : Previous(Cursor), Cursor, "");
                break;
            case ConsoleKey.W when ctrl:
                Replace(PreviousWord(), Cursor, "");
                break;
            case ConsoleKey.K when ctrl:
                Replace(Cursor, LineEnd(Cursor), "");
                break;
            case ConsoleKey.U when ctrl:
                Replace(LineStart(Cursor), Cursor, "");
                break;
            case ConsoleKey.Home:
            case ConsoleKey.A when ctrl:
                Cursor = ctrl && key.Key == ConsoleKey.Home ? 0 : LineStart(Cursor);
                break;
            case ConsoleKey.End:
            case ConsoleKey.E when ctrl:
                Cursor = ctrl && key.Key == ConsoleKey.End ? Text.Length : LineEnd(Cursor);
                break;
            case ConsoleKey.LeftArrow:
                Cursor = ctrl || alt ? PreviousWord() : Previous(Cursor);
                break;
            case ConsoleKey.RightArrow:
                Cursor = ctrl || alt ? NextWord() : Next(Cursor);
                break;
            case ConsoleKey.UpArrow:
                MoveLine(-1);
                break;
            case ConsoleKey.DownArrow:
                MoveLine(1);
                break;
            case ConsoleKey.P when ctrl:
                Recall(-1);
                break;
            case ConsoleKey.N when ctrl:
                Recall(1);
                break;
            case ConsoleKey.Tab:
                Complete(shift);
                break;
            case ConsoleKey.Escape:
                Replace(0, Text.Length, "");
                break;
            default:
                if (!char.IsControl(key.KeyChar))
                    Insert(key.KeyChar.ToString());
                break;
        }
        return EditorAction.Continue;
    }

    private int LineStart(int at) => at == 0 ? 0 : Text.LastIndexOf('\n', at - 1) + 1;
    private int LineEnd(int at) => Text.IndexOf('\n', at) is >= 0 and var end ? end : Text.Length;
    private int Previous(int at) => at == 0 ? 0 : StringInfo.ParseCombiningCharacters(Text[..at])[^1];
    private int Next(int at) => at >= Text.Length ? at : at + StringInfo.GetNextTextElementLength(Text, at);

    private int PreviousWord()
    {
        int position = Cursor;
        while (position > 0 && char.IsWhiteSpace(Text[position - 1]))
            position--;
        while (position > 0 && !char.IsWhiteSpace(Text[position - 1]))
            position--;
        return position;
    }

    private int NextWord()
    {
        int position = Cursor;
        while (position < Text.Length && !char.IsWhiteSpace(Text[position]))
            position++;
        while (position < Text.Length && char.IsWhiteSpace(Text[position]))
            position++;
        return position;
    }

    internal void Load(string text)
    {
        _references = null;
        _completions = null;
        Replace(0, Text.Length, text);
    }

    internal async Task<bool> CompleteReferenceAsync(ReferenceCompletion suggest, bool reverse, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Text.StartsWith('/') || !Text.AsSpan(0, Cursor).Contains('@')) return false;
        int length;
        if (_references == null)
        {
            var matches = await suggest(Text, Cursor, token);
            token.ThrowIfCancellationRequested();
            if (matches.Count == 0) return false;
            _references = matches;
            _selection = reverse ? matches.Count - 1 : 0;
            length = matches[_selection].Length;
        }
        else
        {
            length = _references[_selection].Text.Length;
            _selection = (_selection + (reverse ? -1 : 1) + _references.Count) % _references.Count;
        }
        var item = _references[_selection];
        Replace(item.Start, item.Start + length, item.Text);
        return true;
    }

    private void Insert(string value) => Replace(Cursor, Cursor, value);

    internal bool Paste(string text)
    {
        if (text.Length == 0 || text.Length > TerminalPaste.Limit - Text.Length) return false;
        _references = null;
        _completions = null;
        Insert(text);
        return true;
    }

    private void Replace(int start, int end, string value)
    {
        Text = string.Concat(Text.AsSpan(0, start), value, Text.AsSpan(end));
        if (Text.Length == 0) Recalled = false;
        Cursor = start + value.Length;
    }

    private void MoveLine(int direction)
    {
        int start = LineStart(Cursor);
        int end = LineEnd(Cursor);
        if (direction < 0 && start == 0 || direction > 0 && end == Text.Length)
        {
            Recall(direction);
            return;
        }
        int column = StringInfo.ParseCombiningCharacters(Text[start..Cursor]).Length;
        int target = direction < 0 ? LineStart(start - 1) : end + 1;
        int limit = LineEnd(target);
        while (column-- > 0 && target < limit)
            target = Next(target);
        Cursor = target;
    }

    private void Recall(int direction)
    {
        int index = Math.Clamp(_historyIndex + direction, 0, history.Count);
        if (index == _historyIndex)
            return;
        if (_historyIndex == history.Count)
            _draft = Text;
        _historyIndex = index;
        Recalled = index != history.Count;
        Replace(0, Text.Length, index == history.Count ? _draft : history[index]);
    }

    private void Complete(bool reverse)
    {
        if (_completions == null)
        {
            bool skin = commands.Contains("/skin") && Text.StartsWith("/skin ", StringComparison.OrdinalIgnoreCase);
            if (Cursor != Text.Length || !Text.StartsWith('/') || !skin && Text.Any(char.IsWhiteSpace))
            {
                Insert("    ");
                return;
            }
            var choices = skin ? TerminalSkinStyle.Choices.Select(c => "/skin " + c.Name) : commands;
            _completions = choices.Where(s => s.StartsWith(Text, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).ToArray();
            _selection = reverse ? _completions.Length - 1 : 0;
        }
        else if (_completions.Length > 0)
            _selection = (_selection + (reverse ? -1 : 1) + _completions.Length) % _completions.Length;
        if (_completions.Length > 0)
            Replace(0, Text.Length, _completions[_selection] + " ");
    }
}
