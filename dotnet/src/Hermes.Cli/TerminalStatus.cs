using Hermes.Application;

namespace Hermes.Cli;

// A snapshot is prepared once per idle prompt. Repainting for every keystroke
// never reads a profile, inspects the workspace or contacts a connected owner.
internal sealed record TerminalStatus(TerminalSurface Surface, string Model, int Window, int? Context, bool Estimated,
    long? LastInput, bool Held, int Files, int? Battery)
{
    internal static string Mark(BusyIndicator style) => style switch
    {
        BusyIndicator.Ascii => "[...]",
        BusyIndicator.Emoji => "🤖",
        BusyIndicator.Unicode => "⠿",
        _ => "(•‿•)"
    };

    internal string? Render(int width, int height)
    {
        int columns = Math.Min(140, (width > 0 ? width : 80) - 1);
        if (columns < 12 || height is > 0 and < 4) return null;
        string mode = Surface switch
        {
            TerminalSurface.Connected => "Connected",
            TerminalSurface.Local => "GGUF",
            _ => "Private"
        };
        string space = columns < 40 ? " " : "  ·  ";
        string label = string.IsNullOrEmpty(Model) ? mode : Model;
        string context = Window <= 0 ? "" : Context is { } used
            ? $"ctx {(Estimated ? "~" : "")}{used}/{Window}" : $"ctx {Window}";
        int reserve = context.Length == 0 ? 0 : space.Length + context.Length;
        int budget = Math.Min(columns < 40 ? 16 : 40, Math.Max(6, columns - reserve));
        if (TerminalPalette.Measure(label) > budget)
            label = TerminalPalette.Fit(label, budget - 1) + "…";
        Append(context);
        if (Held) Append(Surface == TerminalSurface.Connected ? "check /q" : "queue held");
        if (Files > 0) Append(Files == 1 ? "1 file" : $"{Files} files");
        if (Battery is >= 0 and <= 100) Append($"battery {Battery}%");
        if (LastInput is >= 0) Append($"last in {LastInput}");
        if (Model.Length != 0) Append(mode);
        return label;

        void Append(string item)
        {
            if (item.Length > 0 && TerminalPalette.Measure(label) + space.Length + item.Length <= columns)
                label += space + item;
        }
    }
}
