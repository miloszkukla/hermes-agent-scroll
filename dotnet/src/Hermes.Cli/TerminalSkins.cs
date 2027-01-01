using System.Text;
using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private void ChangeSkin(string option, bool connected, string scope)
    {
        if (option.Length == 0)
        {
            output.WriteLine("Current skin   " + (_display.Skin is { } current
                ? DisplayPreferences.SkinName(current) : "plain (no selection)"));
            foreach (var choice in TerminalSkinStyle.Choices)
                output.WriteLine($"  {(choice.Id == _display.Skin ? '●' : ' ')} {choice.Name,-15} {choice.Description}");
            output.WriteLine("Use /skin NAME to change the terminal colors.");
            return;
        }

        if (TerminalSkinStyle.Choices.FirstOrDefault(c => c.Name == option) is not { } selected)
        {
            diagnostics.WriteLine("Unknown skin. Use /skin to list the built-in names.");
            return;
        }

        _display = connected ? _display with { Skin = selected.Id } : DisplayPreferences.SetSkin(_host.Profile, selected.Id);
        ApplySkin();
        output.WriteLine($"Skin {selected.Name} selected for {scope}." +
            (_editor?.Skin == null ? "   Colors are disabled in this terminal." : ""));
    }

    private void ApplySkin()
    {
        if (_editor == null || _editor.Skin?.Id == _display.Skin) return;
        _editor.Skin = TerminalSkinStyle.Resolve(_display.Skin, _displaySurface != null,
            Environment.GetEnvironmentVariable("TERM"), Environment.GetEnvironmentVariable("COLORTERM"),
            Environment.GetEnvironmentVariable("NO_COLOR"), Environment.GetEnvironmentVariable("COLORFGBG"));
    }
}

// Only closed, built-in colors reach the renderer. All editing and cursor calculations
// use the original plain frame. No color escapes are stored in the prompt or history.
internal sealed class TerminalSkinStyle
{
    internal sealed record Palette(TerminalSkin Id, string Description, char Mark, int Prompt, int Bar, int BarText,
        int Menu, int Selection, int Title)
    {
        internal string Name => DisplayPreferences.SkinName(Id);
    }

    internal static IReadOnlyList<Palette> Choices { get; } = Array.AsReadOnly<Palette>([
        new(TerminalSkin.Default, "Classic Hermes gold", '❯', 0xFFF8DC, 0x1A1A2E, 0xC0C0C0, 0x1A1A2E, 0x333355, 0xFFD700),
        new(TerminalSkin.Ares, "Crimson and bronze", '⚔', 0xF1E6CF, 0x2A1212, 0xF1E6CF, 0x2A1212, 0x5C221D, 0xC7A96B),
        new(TerminalSkin.Mono, "Neutral gray", '❯', 0xC9D1D9, 0x1F1F1F, 0xC9D1D9, 0x1F1F1F, 0x464646, 0xE6EDF3),
        new(TerminalSkin.Slate, "Slate and sky blue", '❯', 0xC9D1D9, 0x151C2F, 0xC9D1D9, 0x151C2F, 0x324867, 0x7EB8F6),
        new(TerminalSkin.Daylight, "Blue on a light terminal", '❯', 0x111827, 0xE5EDF8, 0x111827, 0xF8FAFC, 0xDBEAFE, 0x0F172A),
        new(TerminalSkin.WarmLightmode, "Warm paper for a light terminal", '❯', 0x2C1810, 0xF5F0E8, 0x2C1810, 0xF5EFE0, 0xE8DCC8, 0x5C3D11),
        new(TerminalSkin.Poseidon, "Ocean blue and sea foam", 'Ψ', 0xEAF7FF, 0x0F2440, 0xEAF7FF, 0x0F2440, 0x254D73, 0xA9DFFF),
        new(TerminalSkin.Sisyphus, "Graphite and silver", '◉', 0xF5F5F5, 0x202020, 0xD3D3D3, 0x202020, 0x585858, 0xF5F5F5),
        new(TerminalSkin.Charizard, "Orange and amber", '✦', 0xFFF0D4, 0x2B160E, 0xFFF0D4, 0x0B0503, 0x4A1B07, 0xFFD39A)
    ]);

    private const string Reset = "\u001b[0m";
    internal TerminalSkin Id { get; }
    private readonly char _mark;
    private readonly string _prompt;
    private readonly string _bar;
    private readonly string _menu;
    private readonly string _selected;

    internal static TerminalSkinStyle? Resolve(TerminalSkin? id, bool terminal, string? term, string? colorTerm,
        string? noColor, string? colorFgBg)
    {
        if (!terminal || id == null || noColor != null || string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase) ||
            Choices.FirstOrDefault(c => c.Id == id) is not { } palette) return null;
        if (id == TerminalSkin.Default && colorFgBg?.Length <= 32 && colorFgBg.Split(';')[^1] is "7" or "15" or "231")
            palette = palette with { Prompt = 0x5C4718, Bar = 0xF5F5F5, BarText = 0x6F6F6F,
                Menu = 0xF5F5F5, Selection = 0xE0D1BF, Title = 0x5C4718 };
        bool indexed = term?.EndsWith("256color", StringComparison.OrdinalIgnoreCase) == true &&
            !string.Equals(colorTerm, "truecolor", StringComparison.OrdinalIgnoreCase) && colorTerm != "24bit";
        return new(palette, indexed);
    }

    private TerminalSkinStyle(Palette palette, bool indexed)
    {
        Id = palette.Id;
        _mark = palette.Mark;
        _prompt = Color(38, palette.Prompt);
        _bar = Color(48, palette.Bar) + Color(38, palette.BarText);
        _menu = Color(48, palette.Menu) + Color(38, palette.Prompt);
        _selected = Color(48, palette.Selection) + Color(38, palette.Title) + "\u001b[1m";

        string Color(int mode, int rgb)
        {
            int r = rgb >> 16, g = (rgb >> 8) & 255, b = rgb & 255;
            if (!indexed) return FormattableString.Invariant($"\u001b[{mode};2;{r};{g};{b}m");
            // xterm's fixed gray ramp and 6 × 6 × 6 color cube avoid user-defined system colors.
            int index = r == g && g == b ? 232 + Math.Clamp((r - 3) / 10, 0, 23) :
                16 + 36 * Level(r) + 6 * Level(g) + Level(b);
            return FormattableString.Invariant($"\u001b[{mode};5;{index}m");
        }

        static int Level(int value) => value < 48 ? 0 : value < 115 ? 1 : (value - 35) / 40;
    }

    internal void Append(StringBuilder output, TerminalEditor.Frame frame, int row)
    {
        var line = frame.Lines[row];
        if (frame.PaletteSelection is { } selected)
            output.Append(row == selected ? _selected : _menu).Append(line).Append(Reset);
        else if (frame.HasStatus && row == 0)
            output.Append(_bar).Append(line).Append(Reset);
        else if (row == (frame.HasStatus ? 1 : 0) && frame.PromptLength >= 2)
        {
            int end = frame.PromptLength;
            output.Append(_prompt).Append(line, 0, end - 2).Append(_mark).Append(' ').Append(Reset);
            output.Append(line, end, line.Length - end);
        }
        else output.Append(line);
    }
}
