using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal ReadingPreferences Reading { get; private set; } = new();

    private string? LoadReading()
    {
        try { ApplyReading(ReadingPreferences.Read(_host.Profile), _host.Settings); }
        catch (Exception ex) when (ReadingError(ex))
        {
            ApplyReading(new(), _host.Settings);
            return "Using default reading settings. Check reading.json in the local Hermes home.";
        }
        return null;
    }

    private static bool ReadingError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException;

    private void ApplyReading(ReadingPreferences value, Preferences appearance)
    {
        var left = PrimaryPane.ReadingAnchor();
        var right = _rightPane?.ReadingAnchor();
        Reading = value;
        Skins.SizeText(Panes.Resources, appearance.ChatTextSize, value.Scale);
        Sidebar.Resources["SessionTitleLines"] = value.Density == SessionDensity.Detailed ? 2 : 1;
        Sidebar.Resources["SessionShowDate"] = value.Density != SessionDensity.Compact;
        Sidebar.Resources["SessionShowActivity"] = value.Density == SessionDensity.Detailed;
        left?.Invoke();
        right?.Invoke();
    }

    private bool AdjustReading(KeyEventArgs e)
    {
        if (!_ready || _closing || _checkingClose || _settingsOpen || OwnedWindows.Any(w => w.IsVisible) ||
            (e.KeyModifiers & ~KeyModifiers.Shift) is not (KeyModifiers.Meta or KeyModifiers.Control) ||
            FocusManager?.GetFocusedElement() is TextBox input && input != Chat.Composer) return false;
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        // Punctuation moves between layouts. Use the character when the platform supplies it.
        int? direction = e.KeySymbol switch
        {
            "+" or "=" => 1,
            "-" when !shift => -1,
            "0" when !shift => 0,
            null or "" when e.Key is Key.OemPlus or Key.Add => 1,
            null or "" when !shift && e.Key is Key.OemMinus or Key.Subtract => -1,
            null or "" when !shift && e.Key is Key.D0 or Key.NumPad0 => 0,
            _ => null
        };
        if (direction == null) return false;
        try
        {
            var stored = ReadingPreferences.Read(_host.Profile);
            var next = stored.Step(direction.Value);
            if (next != stored) next.Save(_host.Profile, stored);
            if (next != Reading) ApplyReading(next, _host.Settings);
        }
        catch (Exception ex) when (ReadingError(ex))
        {
            Status.Text = "Chat size unchanged. Check local reading settings.";
        }
        return true;
    }

    internal async Task ReadingSettingsAsync(Window? owner = null, Preferences? preview = null)
    {
        var host = _host;
        var stored = ReadingPreferences.Read(host.Profile);
        var selected = stored;
        var sheet = new Sheet("Reading settings", "Apply", 580, 565);
        var choices = new WrapPanel();
        var buttons = new Dictionary<int, Button>();
        var density = new ComboBox { ItemsSource = Enum.GetValues<SessionDensity>(), SelectedItem = stored.Density };
        var sample = new MarkdownView { Markdown = "Review the **release notes** and run `dotnet test`." };
        var title = Ui.Label("Release checklist", "section");
        var date = Ui.Label("Updated " + DateTimeOffset.Now.ToString("g"), "muted");
        var activity = Ui.Label("Pinned · Current chat", "muted");
        var summary = Ui.Label("", "muted");
        var appearance = preview ?? host.Settings;

        void Select(int scale)
        {
            selected = new(scale, (SessionDensity?)density.SelectedItem ?? SessionDensity.Compact);
            foreach (var (percent, button) in buttons)
            {
                button.Classes.Set("primary", percent == scale);
                button.Classes.Set("outline", percent != scale);
                AutomationProperties.SetName(button, $"{percent}%" + (percent == scale ? " selected" : ""));
            }
            Skins.SizeText(sample.Resources, appearance.ChatTextSize, scale);
            date.IsVisible = selected.Density != SessionDensity.Compact;
            activity.IsVisible = selected.Density == SessionDensity.Detailed;
            summary.Text = selected.Density switch
            {
                SessionDensity.Compact => "Title and age",
                SessionDensity.Comfortable => "Title, age and local update time",
                _ => "Longer titles, local update time and activity"
            };
        }

        foreach (int scale in ReadingPreferences.Presets)
        {
            var button = Ui.Button($"{scale}%", (_, _) => Select(scale));
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.Width = 81;
            button.Margin = new Thickness(0, 0, 6, 4);
            buttons.Add(scale, button);
            choices.Children.Add(button);
        }
        density.SelectionChanged += (_, _) => Select(selected.Scale);
        var shortcut = OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl";
        sheet.Form.Children.Add(Ui.Field("Chat text scale", choices,
            $"Hold {shortcut} and press + or − in chat. {shortcut}+0 restores the 110% default."));
        sheet.Form.Children.Add(ReadingSample(sample));
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("Session list", density), summary, "180,*"));
        summary.VerticalAlignment = VerticalAlignment.Center;
        sheet.Form.Children.Add(ReadingSample(new StackPanel { Spacing = 3, Children = { title, date, activity } }));
        sheet.Form.Children.Add(Ui.Label("Apply saves these choices across local profiles. Each profile keeps its own base font size.", "muted"));
        sheet.Actions.Children.Insert(0, Ui.Button("Reset", (_, _) =>
        {
            density.SelectedItem = SessionDensity.Compact;
            Select(ReadingPreferences.DefaultScale);
        }, "flat"));
        Select(stored.Scale);
        sheet.Save = () =>
        {
            if (host != _host || _closing) throw new OperationCanceledException();
            selected.Save(host.Profile, stored);
            ApplyReading(selected, appearance);
            return Task.CompletedTask;
        };
        await sheet.OpenAsync(owner ?? this, buttons[stored.Scale], _lifetime.Token);
    }

    private static Border ReadingSample(Control content)
    {
        var surface = new Border { Padding = new(16, 12), CornerRadius = new(8), Child = content };
        surface.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Surface"));
        return surface;
    }
}

public sealed partial class ChatView
{
    // Keep an earlier message in view as its neighbours reflow. Following panes stay at the live end.
    internal Action? ReadingAnchor()
    {
        if (_chat is not { Empty: false, LoadingHistory: false } chat || _moving || _scroll == null) return null;
        if (chat.Following && !chat.ReadingHistory) return () => Follow();
        var first = Transcript.GetRealizedContainers().OfType<ListBoxItem>()
            .Select(c => (Row: c.DataContext as ChatItem, Top: c.TranslatePoint(default, Transcript)?.Y, c.Bounds.Height))
            .Where(item => item.Row != null && item.Top + item.Height > 0)
            .OrderBy(item => item.Top).FirstOrDefault();
        if (first.Row == null || first.Top == null) return null;
        return () =>
        {
            if (_chat != chat || _scroll == null || !chat.DisplayedItems.Contains(first.Row)) return;
            _moving = true;
            try
            {
                Transcript.UpdateLayout();
                if (Transcript.ContainerFromItem(first.Row) == null)
                {
                    Transcript.ScrollIntoView(first.Row);
                    Transcript.UpdateLayout();
                }
                if (Transcript.ContainerFromItem(first.Row) is { } row && row.TranslatePoint(default, Transcript) is { } point)
                {
                    double desired = Math.Max(first.Top.Value, 1 - row.Bounds.Height);
                    _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, _scroll.Offset.Y + point.Y - desired));
                }
            }
            finally { _moving = false; }
        };
    }
}
