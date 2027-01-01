using System.Globalization;
using System.Text;

namespace Hermes.Cli;

internal sealed class TerminalPalette
{
    internal const int Limit = 128;
    private readonly IReadOnlyList<TerminalCommand> _catalog;
    private readonly bool _browse;
    private int _page = 10;
    private char _high;
    internal string Query { get; private set; }
    internal int Index { get; private set; }
    internal IReadOnlyList<TerminalCommand> Rows { get; private set; }

    internal TerminalPalette(IReadOnlyList<TerminalCommand> catalog, string query, bool browse)
    {
        _catalog = catalog;
        _browse = browse;
        Query = query;
        Rows = Search(catalog, query);
    }

    // Same rank order as cli_modal_mixin.py. Do not combine words from an
    // unrelated description to make a loose character-by-character match.
    internal static IReadOnlyList<TerminalCommand> Search(IReadOnlyList<TerminalCommand> catalog, string query)
    {
        var text = query.Trim();
        if (text.Length == 0) return catalog;
        var needle = text.TrimStart('/').ToLowerInvariant();
        return catalog.Select(row => (Row: row, Rank: Rank(row))).Where(r => r.Rank >= 0)
            .OrderBy(r => r.Rank).Select(r => r.Row).ToArray();

        int Rank(TerminalCommand row)
        {
            string name = row.Name.TrimStart('/').ToLowerInvariant();
            if (name == needle) return 0;
            if (name.StartsWith(needle, StringComparison.Ordinal)) return 1;
            if (name.Contains(needle, StringComparison.Ordinal)) return 2;
            int at = 0;
            foreach (char c in name)
                if (c == needle[at] && ++at == needle.Length) return 3;
            return row.Description.Contains(text, StringComparison.OrdinalIgnoreCase) ? 4 : -1;
        }
    }

    // A selected row is always a literal catalog command. Nothing is dispatched here.
    internal bool Handle(ConsoleKeyInfo key, out string? selected)
    {
        selected = null;
        bool control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (!char.IsLowSurrogate(key.KeyChar)) _high = default;
        switch (key.Key)
        {
            case ConsoleKey.Escape:
            case ConsoleKey.C when control:
                return false;
            case ConsoleKey.Enter:
            case ConsoleKey.J when control:
                if (!_browse && Rows.Count != 0) selected = Rows[Index].Name + " ";
                return false;
            case ConsoleKey.Home: Index = 0; break;
            case ConsoleKey.End: Index = Math.Max(0, Rows.Count - 1); break;
            case ConsoleKey.UpArrow: Move(-1); break;
            case ConsoleKey.DownArrow: Move(1); break;
            case ConsoleKey.PageUp: Move(-_page); break;
            case ConsoleKey.PageDown: Move(_page); break;
            case ConsoleKey.U when control: Filter(""); break;
            case ConsoleKey.Backspace:
                if (Query.Length != 0) Filter(Query[..StringInfo.ParseCombiningCharacters(Query)[^1]]);
                break;
            default:
                if (char.IsHighSurrogate(key.KeyChar)) _high = key.KeyChar;
                else if (!char.IsControl(key.KeyChar))
                {
                    string value = char.IsLowSurrogate(key.KeyChar) && _high != 0
                        ? new string([_high, key.KeyChar]) : key.KeyChar.ToString();
                    _high = default;
                    if (value.Length + Query.Length <= Limit && TerminalText.ValidNote(value)) Filter(Query + value);
                }
                break;
        }
        return true;

        void Move(int delta) => Index = Math.Clamp(Index + delta, 0, Math.Max(0, Rows.Count - 1));
        void Filter(string text)
        {
            Query = text;
            Index = 0;
            Rows = Search(_catalog, text);
        }
    }

    internal TerminalEditor.Frame Layout(int width, int height)
    {
        int columns = Math.Max(1, (width > 0 ? width : 80) - 1);
        int available = Math.Max(1, (height > 0 ? height : 24) - 1);
        var lines = new List<string>();
        int cursor = 0;
        if (available >= 3)
        {
            var title = _browse ? "Browse only · draft kept" : "Command palette";
            lines.Add(Fit($"{title}   {(Rows.Count == 0 ? 0 : Index + 1)}/{Rows.Count}", columns));
        }
        int row = lines.Count;
        if (available >= 2)
        {
            string label = columns > 12 ? "Find › " : columns > 4 ? "› " : "";
            string filter = Fit(Query, columns - label.Length, tail: true);
            cursor = label.Length + Measure(filter);
            lines.Add(label + filter);
        }
        bool hint = available >= 5;
        _page = Math.Min(10, available - lines.Count - (hint ? 1 : 0));
        int top = Math.Clamp(Index - _page / 2, 0, Math.Max(0, Rows.Count - _page));
        int selected = Rows.Count == 0 ? -1 : lines.Count + Index - top;
        if (Rows.Count == 0) lines.Add(Fit("No matches", columns));
        for (int i = top; i < Math.Min(top + _page, Rows.Count); i++)
        {
            var prefix = columns < 4 ? "" : i == Index ? "› " : "  ";
            lines.Add(Fit(prefix + Rows[i].Label, columns));
        }
        if (hint) lines.Add(Fit(_browse ? "Esc to return to the draft" : "↑↓ choose   Enter stage   Esc back", columns));
        return new(lines.ToArray(), row, cursor) { PaletteSelection = selected };
    }

    internal static int Measure(string text)
    {
        int result = 0;
        var parts = StringInfo.GetTextElementEnumerator(text);
        while (parts.MoveNext()) result += TerminalEditor.Cells(parts.GetTextElement());
        return result;
    }

    internal static string Fit(string text, int limit, bool tail = false)
    {
        if (text.Length * 2 <= limit) return text;
        var offsets = StringInfo.ParseCombiningCharacters(text);
        int used = 0;
        for (int step = 0; step < offsets.Length; step++)
        {
            int i = tail ? offsets.Length - 1 - step : step;
            int start = offsets[i], end = i + 1 == offsets.Length ? text.Length : offsets[i + 1];
            used += TerminalEditor.Cells(text[start..end]);
            if (used > limit) return tail ? text[end..] : text[..start];
        }
        return text;
    }
}
