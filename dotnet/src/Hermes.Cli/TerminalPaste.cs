using System.Globalization;
using System.Text;

namespace Hermes.Cli;

internal readonly record struct TerminalInput(ConsoleKeyInfo KeyInfo, string? Paste = null)
{
    internal ConsoleKey Key => KeyInfo.Key;
    internal ConsoleModifiers Modifiers => KeyInfo.Modifiers;
    internal char KeyChar => KeyInfo.KeyChar;
}

// Only the pending key reader or the foreground editor owns this decoder at a time.
// A split or malformed paste stays inside its envelope until the entire end marker arrives.
internal sealed class TerminalPaste(Func<ConsoleKeyInfo> read, Func<bool> available)
{
    private const string Start = "[200~";
    private const string End = "\u001b[201~";
    internal const int Limit = 128 * 1024;
    private readonly Queue<ConsoleKeyInfo> _ahead = [];
    private readonly StringBuilder _text = new();
    private int _opening;
    private int _closing;
    private bool _inside;
    private bool _reject;
    private bool _reviewEscape;
    internal bool Reviewing { get; set; }

    internal TerminalInput Read() => TryRead(out var result, wait: true) ? result : throw new EndOfStreamException();

    internal bool TryRead(out TerminalInput result, bool wait = false)
    {
        result = default;
        if (_ahead.TryDequeue(out var queued))
        {
            result = new(queued);
            return true;
        }
        while (wait || available())
        {
            var key = read();
            if (_reviewEscape)
            {
                // An isolated Escape can cancel a picker and still be the start of
                // a split paste. Keep the suffix out of the next message.
                _reviewEscape = false;
                if (key.KeyChar == Start[0])
                {
                    _opening = 2;
                    _reject = true;
                    continue;
                }
            }
            if (_inside)
            {
                if (Append(key)) continue;
                result = new(default, Finish());
                return true;
            }
            if (_opening != 0)
            {
                if (key.KeyChar != Start[_opening - 1])
                {
                    for (int i = 0; i < _opening - 1; i++)
                        _ahead.Enqueue(new(Start[i], (ConsoleKey)0, false, false, false));
                    _ahead.Enqueue(key);
                    _opening = 0;
                    _reject = false;
                    result = new(new('\u001b', ConsoleKey.Escape, false, false, false));
                    return true;
                }
                if (_opening++ == Start.Length)
                {
                    _opening = 0;
                    _inside = true;
                }
                continue;
            }
            if (key.Key == ConsoleKey.Escape && available())
            {
                _opening = 1;
                continue;
            }
            if (Reviewing && key.Key == ConsoleKey.Escape) _reviewEscape = true;
            result = new(key);
            return true;
        }
        return false;
    }

    // Preserve the usual Unix ESC + Enter and double-Escape shortcuts for non-paste keys.
    internal bool TryFollowingEscape(out ConsoleKeyInfo following) => _ahead.TryDequeue(out following);

    internal void DiscardAvailable()
    {
        while (TryRead(out _)) { }
        if (_inside || _opening != 0) _reject = true;
    }

    private bool Append(ConsoleKeyInfo key)
    {
        char c = key.KeyChar;
        if (c == End[_closing])
        {
            _closing++;
            return _closing != End.Length;
        }
        if (_closing > 0) _reject = true;
        _closing = c == End[0] ? 1 : 0;
        if (_reject) return true;
        if (_text.Length >= Limit || c != '\n' && c != '\r' && c != '\t' && char.IsControl(c) ||
            key.Modifiers.HasFlag(ConsoleModifiers.Alt))
            _reject = true;
        else _text.Append(c);
        return true;
    }

    private string Finish()
    {
        string value = _reject ? "" : _text.ToString().ReplaceLineEndings("\n");
        _inside = _reject = false;
        _closing = 0;
        _text.Clear();
        return Encoding.UTF8.GetByteCount(value) <= Limit && !value.EnumerateRunes().Any(rune =>
            rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) ? value : "";
    }
}
