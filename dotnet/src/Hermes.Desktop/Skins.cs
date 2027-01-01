using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop;

internal sealed record Palette(string Canvas, string Card, string Sidebar, string Input, string Ink, string Accent);
internal sealed record Skin(string Id, string Name, Palette Dark, Palette? Light = null)
{
    internal bool DarkOnly => Light == null;
    public override string ToString() => Name;
}

internal sealed record AccentOption(string Id, string Name, string? Hex = null)
{
    public override string ToString() => Name;
}

/// <summary>Desktop seed colors from main's shared theme presets, mapped onto Avalonia resources.</summary>
internal static class Skins
{
    internal static IReadOnlyList<Skin> All { get; } =
    [
        new("nous", "Nous",
            new("#08081C", "#13132B", "#10102B", "#191934", "#FAFAFF", "#353BE4"),
            new("#EBECF8", "#F9F9FF", "#F0F1FB", "#FFFFFF", "#161735", "#353BE4")),
        new("nous-alt", "Nous Alt",
            new("#0D2F86", "#12378F", "#09286F", "#0B2566", "#FFE6CB", "#0053FD"),
            new("#F8FAFF", "#FFFFFF", "#F3F7FF", "#E0EAFF", "#17171A", "#0053FD")),
        new("github", "GitHub",
            new("#0D1117", "#010409", "#010409", "#0D1117", "#E6EDF3", "#4F9E5E"),
            new("#FFFFFF", "#F6F8FA", "#F6F8FA", "#FFFFFF", "#1F2328", "#196D31")),
        new("catppuccin", "Catppuccin",
            new("#1E1E2E", "#181825", "#181825", "#313244", "#CDD6F4", "#CBA6F7"),
            new("#EFF1F5", "#E6E9EF", "#E6E9EF", "#CCD0DA", "#4C4F69", "#6D2EBF")),
        new("everforest", "Everforest",
            new("#2D353B", "#2D353B", "#2D353B", "#2D353B", "#D3C6AA", "#A7C080"),
            new("#FDF6E3", "#FDF6E3", "#FDF6E3", "#FDF6E3", "#5C6A72", "#586B35")),
        new("solarized", "Solarized",
            new("#002B36", "#002B36", "#001F26", "#073642", "#839496", "#6EA1C4"),
            new("#FDF6E3", "#D3CBB7", "#EEE8D5", "#DDD6C1", "#1F1F1F", "#675E34")),
        new("classic", "Classic Hermes",
            new("#1A1A2E", "#1A1A2E", "#151525", "#24243A", "#FFF8DC", "#FFBF00"),
            new("#F5F5F5", "#FBFAF5", "#F1EFE6", "#FFFFFF", "#2B2109", "#D89B04")),
        new("midnight", "Midnight", new("#08081C", "#0D0D28", "#06061A", "#1E1E52", "#DDD6FF", "#8B80E8")),
        new("ember", "Ember", new("#160800", "#1E0E04", "#100600", "#3A1C08", "#FFD8B0", "#D97316")),
        new("mono", "Mono", new("#0E0E0E", "#141414", "#0A0A0A", "#2A2A2A", "#EAEAEA", "#9A9A9A")),
        new("noir", "Noir",
            new("#000000", "#101010", "#09090B", "#141416", "#F5F5F5", "#E4E4E7"),
            new("#FAFAFA", "#FFFFFF", "#F4F4F4", "#E4E4E4", "#181818", "#181818")),
        new("cyberpunk", "Cyberpunk", new("#000A00", "#001200", "#000600", "#003000", "#00FF41", "#00FF41")),
        new("slate", "Slate", new("#0D1117", "#161B22", "#090D13", "#30363D", "#C9D1D9", "#58A6FF"))
    ];

    internal static IReadOnlyList<AccentOption> Accents { get; } =
    [
        new("theme", "Theme color"), new("mono", "Mono"), new("green", "GitHub green", "#2EA043"),
        new("cyan", "Cyber cyan", "#00D5FF"), new("nous", "Nous blue", "#0053FD"),
        new("violet", "Ultraviolet", "#8A2BE2"), new("pink", "Barbie pink", "#E0218A"),
        new("red", "Electric red", "#FF073A"), new("orange", "Safety orange", "#FF6A00")
    ];

    private static readonly string[] PaintKeys = ["Canvas", "Stage", "Side", "Solid", "Composer", "Text", "Dim", "Secondary",
        "Code", "Surface", "Stroke", "Hover", "Selected", "AccentInk", "Primary", "PrimaryHover", "OnAccent",
        "AgentInk", "AgentSubtleInk", "AgentFill", "AgentBadge", "Spectrum", "Success", "Danger"];

    internal static Skin Find(string id) => All.FirstOrDefault(p => p.Id == id) ?? All[0];

    internal static Color AccentColor(string id, Palette colors, bool dark) => Color.Parse(id switch
    {
        "mono" => dark ? "#FFFFFF" : "#000000",
        _ when id.StartsWith('#') && Preferences.ValidAccent(id) => id,
        _ => Accents.FirstOrDefault(p => p.Id == id)?.Hex ?? colors.Accent
    });

    internal static double Luminance(Color color)
    {
        static double Channel(byte value) => value / 255d <= .04045 ? value / 3294.6 : Math.Pow((value / 255d + .055) / 1.055, 2.4);
        return .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
    }

    private static Color Mix(Color a, Color b, double ratio)
    {
        byte Blend(byte x, byte y) => (byte)Math.Round(x + (y - x) * ratio);
        return new Color(255, Blend(a.R, b.R), Blend(a.G, b.G), Blend(a.B, b.B));
    }

    private static Color Readable(Color text, Color background, double minimum)
    {
        double baseLevel = Luminance(background) + .05;
        var target = baseLevel > .229 ? Colors.Black : Colors.White;
        for (int i = 0; i <= 20; i++)
        {
            var next = Mix(text, target, i / 20d);
            double level = Luminance(next) + .05;
            if (Math.Max(level, baseLevel) / Math.Min(level, baseLevel) >= minimum) return next;
        }
        return target;
    }

    internal static void SizeText(IResourceDictionary resources, int baseline, int percent)
    {
        double scale = (double)percent / ReadingPreferences.DefaultScale;
        double size = Math.Max(12, baseline * scale);
        double code = Math.Max(11, (baseline - 2) * scale);
        resources["EditorTextSize"] = Math.Max(13, (baseline + 1) * scale);
        resources["ChatTextSize"] = size;
        resources["ChatLineHeight"] = Math.Round(size * 1.6);
        resources["CodeTextSize"] = code;
        resources["CodeLineHeight"] = Math.Round(code * 1.54);
        resources["ChatCaptionSize"] = Math.Max(12, 13 * scale);
        int level = 1;
        foreach (var offset in new[] { 9, 5, 2 })
        {
            double heading = size + offset * scale;
            resources[$"Heading{level}TextSize"] = heading;
            resources[$"Heading{level}LineHeight"] = Math.Max(heading + 10 * scale, Math.Ceiling(heading * 1.3));
            level++;
        }
    }

    internal static void Paint(App app, Preferences settings)
    {
        var resources = app.Resources;
        var skin = Find(settings.Skin);
        bool dark = skin.DarkOnly || app.ActualThemeVariant != ThemeVariant.Light;
        var palette = dark ? skin.Dark : skin.Light!;
        resources["ChatFont"] = settings.ChatFont switch
        {
            ChatTypeface.System => FontFamily.Default,
            ChatTypeface.Mono => Ui.Font("MonoFont"),
            _ => Ui.Font("BodyFont")
        };
        SizeText(resources, settings.ChatTextSize, ReadingPreferences.DefaultScale);

        // Removing the local overrides restores the stock theme dictionaries (including gradients).
        if (skin.Id == "nous")
        {
            foreach (var key in PaintKeys) resources.Remove(key);
            if (settings.Accent == "theme") return;
        }

        var canvas = Color.Parse(palette.Canvas);
        var card = Color.Parse(palette.Card);
        var text = Readable(Color.Parse(palette.Ink), canvas, 5.2);
        var accent = AccentColor(settings.Accent, palette, dark);
        var onAccent = Luminance(accent) > .179 ? Colors.Black : Colors.White;
        void Set(string key, Color color, byte alpha = 255) =>
            resources[key] = new ImmutableSolidColorBrush(new Color(alpha, color.R, color.G, color.B));
        if (skin.Id != "nous")
        {
            Set("Canvas", canvas);
            Set("Stage", canvas, 238);
            Set("Side", Color.Parse(palette.Sidebar), 248);
            Set("Solid", card);
            Set("Composer", Color.Parse(palette.Input));
            Set("Text", text);
            Set("Secondary", Readable(Mix(text, card, .15), card, 4.7));
            Set("Dim", Readable(Mix(text, card, .33), card, 4.5));
            Set("Code", Mix(card, dark ? Colors.Black : canvas, .36));
            Set("Stroke", text, 48);
            Set("Surface", text, 18);
            Set("Hover", text, 38);
            Set("Success", Readable(Color.Parse(dark ? "#53DBA7" : "#067141"), card, 4.5));
            Set("Danger", Readable(Color.Parse(dark ? "#FF9F9F" : "#AC2032"), card, 4.5));
        }
        Set("Selected", Readable(accent, card, 3), 59);
        Set("AccentInk", Readable(accent, canvas, 4.7));
        Set("Primary", accent);
        Set("PrimaryHover", Mix(accent, onAccent == Colors.White ? Colors.Black : Colors.White, .12));
        Set("OnAccent", onAccent);
        Set("AgentFill", accent);
        Set("AgentInk", onAccent);
        Set("AgentSubtleInk", onAccent);
        Set("AgentBadge", Mix(accent, onAccent == Colors.White ? Colors.Black : Colors.White, .20));
        Set("Spectrum", accent);
    }
}
