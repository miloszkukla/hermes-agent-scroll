using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Hermes.Application;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task AppearanceAsync(string? skin = null)
    {
        RequireStoppedApi();
        if (_gateway != null) throw new InvalidOperationException("Return to this device to customize a native profile.");
        var host = _host;
        var previous = host.Settings;
        if (!string.IsNullOrWhiteSpace(skin))
        {
            var match = Skins.All.FirstOrDefault(s => s.Id.Equals(skin, StringComparison.OrdinalIgnoreCase) ||
                s.Name.Equals(skin, StringComparison.OrdinalIgnoreCase));
            if (match == null) throw new ArgumentException("Choose a skin by name or enter /skin for the list.");
            previous = previous with { Skin = match.Id };
        }
        try
        {
            await PickAppearanceAsync(this, previous, choice => host.Configure(choice));
        }
        finally { ApplyLook(host.Settings); }
    }

    private void ApplyLook(Preferences value)
    {
        App.SetAppearance(value);
        Skins.SizeText(Panes.Resources, value.ChatTextSize, Reading.Scale);
        SetArt(value);
    }

    private async Task PickAppearanceAsync(Window owner, Preferences original, Action<Preferences> apply,
        CancellationToken cancellationToken = default)
    {
        var sheet = new Sheet("Appearance", "Apply", 780, 740);
        var mode = new ComboBox { ItemsSource = Enum.GetValues<Appearance>(), SelectedItem = original.Theme };
        var artwork = new ComboBox { ItemsSource = ArtworkNames, SelectedItem = original.Artwork };
        var typeface = new ComboBox { ItemsSource = Enum.GetValues<ChatTypeface>(), SelectedItem = original.ChatFont };
        var size = new NumericUpDown
        {
            Minimum = 12, Maximum = 24, Increment = 1, Value = original.ChatTextSize, FormatString = "0", ClipValueToMinMax = true
        };
        var accent = Ui.Input(original.Accent.StartsWith('#') ? original.Accent : "", "#RRGGBB");
        accent.Width = 108;
        accent.MaxLength = 7;
        var swatches = new WrapPanel();
        var cards = new WrapPanel();
        var helper = Ui.Label("", "muted");
        var sample = new MarkdownView { Markdown = "A quick **preview** of your chat text with `inline code`." };
        var skin = Skins.Find(original.Skin);
        string accentId = original.Accent;
        bool updating = false;
        var selected = original;

        void Update()
        {
            if (updating) return;
            updating = true;
            try
            {
                selected = original with
                {
                    Skin = skin.Id, Theme = (Appearance?)mode.SelectedItem ?? original.Theme,
                    Artwork = artwork.SelectedItem as string ?? "none", Accent = accentId,
                    ChatFont = (ChatTypeface?)typeface.SelectedItem ?? original.ChatFont,
                    ChatTextSize = (int)(size.Value ?? original.ChatTextSize)
                };
                ApplyLook(selected);
                Skins.SizeText(sample.Resources, selected.ChatTextSize, Reading.Scale);
                bool dark = sheet.IsVisible ? sheet.ActualThemeVariant != ThemeVariant.Light : ActualThemeVariant != ThemeVariant.Light;
                mode.IsEnabled = !skin.DarkOnly;
                helper.Text = skin.DarkOnly ? skin.Name + " uses its dark palette in every mode." :
                    "Changes are previewed here and in the current window.";
                cards.Children.Clear();
                foreach (var option in Skins.All)
                {
                    var palette = dark || option.Light == null ? option.Dark : option.Light;
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
                    var sampleColors = new Grid { Width = 34, Height = 22, ColumnDefinitions = new("10,*"), Background = Ink(palette.Canvas) };
                    sampleColors.Children.Add(new Border { Background = Ink(palette.Sidebar) });
                    var line = new Border { Background = Ink(palette.Accent), Height = 5, Margin = new(3, 0), CornerRadius = new(1) };
                    Grid.SetColumn(line, 1);
                    sampleColors.Children.Add(line);
                    row.Children.Add(new Border { Child = sampleColors, CornerRadius = new(3), ClipToBounds = true });
                    row.Children.Add(new TextBlock { Text = option.Name, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 });
                    var item = Ui.Button("", (_, _) => { skin = option; Update(); }, "outline");
                    item.Content = row;
                    item.Width = 168;
                    item.Margin = new(0, 0, 8, 8);
                    item.HorizontalContentAlignment = HorizontalAlignment.Left;
                    AutomationProperties.SetName(item, option.Name);
                    if (option == skin)
                    {
                        item.BorderBrush = Ink(Skins.AccentColor(accentId, palette, dark).ToString());
                        item.BorderThickness = new Thickness(2);
                    }
                    cards.Children.Add(item);
                }
                swatches.Children.Clear();
                var current = dark ? skin.Dark : skin.Light ?? skin.Dark;
                foreach (var option in Skins.Accents)
                {
                    var color = Skins.AccentColor(option.Id, current, dark);
                    var item = Ui.Button("", (_, _) =>
                    {
                        accentId = option.Id;
                        if (!string.IsNullOrWhiteSpace(accent.Text)) accent.Text = "";
                        Update();
                    }, "icon");
                    item.Width = item.Height = 34;
                    item.Content = new Border
                    {
                        Background = new SolidColorBrush(color), Width = 20, Height = 20, CornerRadius = new(10),
                        BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.Parse("#4A888888"))
                    };
                    if (option.Id == accentId)
                    {
                        item.BorderBrush = new SolidColorBrush(Color.Parse(current.Ink));
                        item.BorderThickness = new(1.5);
                    }
                    item.Margin = new(0, 0, 4, 0);
                    AutomationProperties.SetName(item, option.Name);
                    ToolTip.SetTip(item, option.Name);
                    swatches.Children.Add(item);
                }
            }
            finally { updating = false; }
        }

        static IBrush Ink(string hex) => new SolidColorBrush(Color.Parse(hex));
        var reset = Ui.Button("Restore default", (_, _) =>
        {
            updating = true;
            mode.SelectedItem = Appearance.Dark;
            artwork.SelectedItem = "ascend";
            typeface.SelectedItem = ChatTypeface.Hermes;
            size.Value = 15;
            accent.Text = "";
            skin = Skins.All[0];
            accentId = "theme";
            updating = false;
            Update();
        }, "flat");
        sheet.Form.Children.Add(Ui.Field("Skin", cards));
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("Mode", mode), Ui.Field("Background artwork", artwork)));
        sheet.Form.Children.Add(helper);
        sheet.Form.Children.Add(Ui.Field("Accent", Ui.Columns(swatches, accent, "*,Auto")));
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("Chat font", typeface), Ui.Field("Base chat text size", size)));
        sheet.Form.Children.Add(sample);
        sheet.Actions.Children.Insert(0, reset);
        mode.SelectionChanged += (_, _) => Update();
        artwork.SelectionChanged += (_, _) => Update();
        typeface.SelectionChanged += (_, _) => Update();
        size.ValueChanged += (_, _) => Update();
        accent.TextChanged += (_, _) =>
        {
            var text = accent.Text ?? "";
            if (text.Length == 0 && accentId.StartsWith('#')) accentId = "theme";
            if (text.StartsWith('#') && Preferences.ValidAccent(text)) accentId = text;
            Update();
        };
        Update();
        sheet.Save = () =>
        {
            if (!string.IsNullOrEmpty(accent.Text))
            {
                if (!accent.Text.StartsWith('#') || !Preferences.ValidAccent(accent.Text))
                    throw new ArgumentException("Enter a six-digit color such as #0053FD, or leave this field empty.");
                accentId = accent.Text;
            }
            Update();
            selected.Validate();
            apply(selected);
            return Task.CompletedTask;
        };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        if (!await sheet.OpenAsync(owner, token: lifetime.Token) && owner.IsVisible)
            ApplyLook(original);
    }
}
