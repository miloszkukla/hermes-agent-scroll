using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.Views;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static Button Swatch(Sheet sheet, string name)
    {
        sheet.UpdateLayout();
        return sheet.Form.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
    }

    private static Color ReadColor(string key)
    {
        var app = Avalonia.Application.Current!;
        Assert.True(app.TryGetResource(key, app.ActualThemeVariant, out var value), "Missing " + key);
        return Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
    }

    [AvaloniaFact]
    public Task AppearancePreviewsValidateCancelAndPersistByProfile() => WithWindowAsync(async (window, _) =>
    {
        Assert.Equal(16, window.Chat.Composer.FontSize);
        var original = window.Host.Settings;
        var originalColor = ReadColor("Canvas");
        var editing = window.AppearanceAsync("classic");
        var sheet = await ModalAsync(window);
        Assert.Equal(Color.Parse("#1A1A2E"), ReadColor("Canvas"));
        Assert.Equal(original, window.Host.Settings);
        Frame(sheet, "appearance");
        var mode = sheet.Form.GetVisualDescendants().OfType<ComboBox>().Single(b => b.SelectedItem is Appearance);
        mode.SelectedItem = Appearance.Light;
        Assert.Equal(ThemeVariant.Light, window.ActualThemeVariant);
        Click(Swatch(sheet, "Cyberpunk"));
        Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);
        Assert.False(mode.IsEnabled);
        Assert.Equal(Color.Parse("#000A00"), ReadColor("Canvas"));
        Click(Swatch(sheet, "Noir"));
        Assert.True(mode.IsEnabled);
        Assert.Equal(ThemeVariant.Light, window.ActualThemeVariant);
        var hex = sheet.Form.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "#RRGGBB");
        hex.Text = "#whoops";
        Click(sheet.Accept);
        Assert.True(sheet.Error.IsVisible);
        Assert.True(sheet.IsVisible);
        Click(sheet.Cancel);
        await editing;
        Assert.Equal(original, window.Host.Settings);
        Assert.Equal(originalColor, ReadColor("Canvas"));
        Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);

        editing = window.AppearanceAsync("Classic Hermes");
        sheet = await ModalAsync(window);
        sheet.UpdateLayout();
        var boxes = sheet.Form.GetVisualDescendants().OfType<ComboBox>().ToList();
        boxes.Single(b => b.SelectedItem is Appearance).SelectedItem = Appearance.Light;
        boxes.Single(b => b.SelectedItem is ChatTypeface).SelectedItem = ChatTypeface.Mono;
        boxes.Single(b => b.SelectedItem is string).SelectedItem = "none";
        sheet.Form.GetVisualDescendants().OfType<NumericUpDown>().Single().Value = 18;
        sheet.Form.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "#RRGGBB").Text = "#12654A";
        Click(sheet.Accept);
        await editing;
        Assert.Equal(Color.Parse("#12654A"), ReadColor("Primary"));
        Assert.Equal(19, window.Chat.Composer.FontSize);
        Assert.Equal(Ui.Font("MonoFont"), window.Chat.Composer.FontFamily);
        var settings = window.Host.Profile.Load();
        Assert.Equal("classic", settings.Skin);
        Assert.Equal(18, settings.ChatTextSize);
        Assert.Equal(ChatTypeface.Mono, settings.ChatFont);
        Assert.Equal(Appearance.Light, settings.Theme);
        Assert.Equal("none", settings.Artwork);
        Assert.Equal("#12654A", settings.Accent);
        window.CurrentChat.Draft = "Test the light palette";
        await window.SendAsync();
        Frame(window, "light-classic");
        await window.SwitchProfileAsync("plain");
        Assert.Equal(originalColor, ReadColor("Canvas"));
        Assert.Equal(16, window.Chat.Composer.FontSize);
        await window.SwitchProfileAsync("default");
        Assert.Equal(19, window.Chat.Composer.FontSize);
        Assert.Equal(Color.Parse("#12654A"), ReadColor("Primary"));
        editing = window.AppearanceAsync();
        sheet = await ModalAsync(window);
        Click(ButtonNamed(sheet, "Restore default"));
        Click(sheet.Accept);
        await editing;
        Assert.Equal("nous", window.Host.Settings.Skin);
        Assert.Equal(originalColor, ReadColor("Canvas"));
        Assert.Equal(16, window.Chat.Composer.FontSize);
    });

    [AvaloniaFact]
    public Task AppearanceInSettingsWaitsForOuterSave() => WithWindowAsync(async (window, _) =>
    {
        foreach (bool save in new[] { false, true })
        {
            var editing = window.SettingsAsync();
            var settings = await ModalAsync(window);
            settings.UpdateLayout();
            settings.Form.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
            Click(ButtonNamed(settings, "Appearance"));
            var sheet = await ChildEditorAsync(settings, "Appearance");
            Click(Swatch(sheet, "Ember"));
            Click(Swatch(sheet, "GitHub green"));
            Click(sheet.Accept);
            await UntilAsync(() => !sheet.IsVisible, "Appearance did not close.");
            Assert.Equal("nous", window.Host.Settings.Skin);
            Assert.Equal(Color.Parse("#160800"), ReadColor("Canvas"));
            Click(save ? settings.Accept : settings.Cancel);
            Assert.Equal(save, await editing);
            Assert.Equal(save ? "ember" : "nous", window.Host.Profile.Load().Skin);
            Assert.Equal(save ? "green" : "theme", window.Host.Profile.Load().Accent);
            Assert.Equal(Color.Parse(save ? "#160800" : "#08081C"), ReadColor("Canvas"));
        }
    });

    [AvaloniaFact]
    public void SkinsExposeEverySavedPresetAndReadableCustomColors()
    {
        Assert.Equal(Preferences.Skins, Skins.All.Select(s => s.Id));
        Assert.Equal(Preferences.Accents, Skins.Accents.Select(s => s.Id));
        static void Readable(string element, string background, double ratio)
        {
            double a = Skins.Luminance(ReadColor(element)) + .05;
            double b = Skins.Luminance(ReadColor(background)) + .05;
            Assert.True(Math.Max(a, b) / Math.Min(a, b) >= ratio, $"{element} is hard to read on {background}.");
        }
        try
        {
            foreach (var skin in Skins.All)
            foreach (var theme in new[] { Appearance.Dark, Appearance.Light })
            foreach (var accent in new[] { "#000000", "#FFFFFF", "#737373", "#809080" })
            {
                App.SetAppearance(new Preferences { Theme = theme, Skin = skin.Id, Accent = accent });
                Readable("OnAccent", "Primary", 4.5);
                Readable("AccentInk", "Canvas", 4.5);
                Readable("Text", "Canvas", 4.5);
                Readable("Dim", "Solid", 4.5);
            }
        }
        finally { App.SetAppearance(Appearance.Dark); }
    }
}
