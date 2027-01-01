using Avalonia.Input.Platform;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Context;

namespace Hermes.Desktop.Views;

internal static class Ui
{
    internal static string Quantity(long value, string one, string? many = null) =>
        $"{value:N0} {(value == 1 ? one : many ?? one + "s")}";

    internal static FontFamily Font(string key) =>
        Avalonia.Application.Current!.TryGetResource(key, null, out var value) && value is FontFamily font
            ? font : FontFamily.Default;

    internal static TextBlock Label(string text, string? style = null)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (style != null) label.Classes.Add(style);
        return label;
    }

    internal static Button Button(string text, EventHandler<RoutedEventArgs> action, string? style = null)
    {
        var button = new Button { Content = text };
        if (style != null) button.Classes.Add(style);
        button.Click += action;
        return button;
    }

    internal static TextBox Input(string? value = null, string? placeholder = null, int lines = 1)
    {
        var editor = new TextBox { Text = value, PlaceholderText = placeholder };
        if (lines > 1)
        {
            editor.AcceptsReturn = true;
            editor.TextWrapping = TextWrapping.Wrap;
            editor.Height = 22 * lines + 16;
        }
        if (placeholder != null) AutomationProperties.SetName(editor, placeholder);
        return editor;
    }

    internal static StackPanel Field(string title, Control control, string? hint = null)
    {
        var label = Label(title, "section");
        AutomationProperties.SetLabeledBy(control, label);
        var field = new StackPanel { Spacing = 6, Children = { label, control } };
        if (hint != null) field.Children.Add(Label(hint, "muted"));
        return field;
    }

    internal static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    internal static Grid Columns(Control left, Control right, string sizes = "*,*")
    {
        var grid = new Grid { ColumnDefinitions = new(sizes), ColumnSpacing = 12 };
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    internal static async Task CopyAsync(Control source, string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(source)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(text);
        }
        catch (Exception ex) { Console.Error.WriteLine("Clipboard unavailable. " + ex.GetType().Name); }
    }

    internal static void Menu(Control target, IEnumerable<(string Label, Action Action)> actions)
    {
        var menu = new MenuFlyout();
        foreach (var (label, action) in actions)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        menu.ShowAt(target);
    }

    internal static string Error(Exception ex) => ex switch
    {
        OperationCanceledException => "Cancelled.",
        _ => SecretRedactor.Redact(ex.Message)
    };
}

/// <summary>Keyboard accessible, owner-modal forms shared by permissions, settings and library editing.</summary>
internal sealed class Sheet : Window
{
    internal StackPanel Form { get; } = new() { Spacing = 16, Margin = new(0, 0, 12, 0) };
    internal StackPanel Actions { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    internal TextBlock Error { get; } = Ui.Label("", "error");
    internal Button Accept { get; }
    internal Button Cancel { get; }
    internal Func<Task>? Save { get; set; }
    private bool _saving;

    internal Sheet(string title, string? primary = "Save", int width = 560, int height = 560)
    {
        Title = title + " · Hermes";
        Width = width;
        Height = height;
        MinHeight = Math.Min(260, height);
        MinWidth = Math.Min(380, width);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var layout = new Grid { RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 16, Margin = new(26, 18, 18, 22) };
        var body = new ScrollViewer { Content = Form };
        var heading = Ui.Label(title, "display");
        layout.Children.Add(heading);
        Grid.SetRow(body, 1);
        layout.Children.Add(body);
        Grid.SetRow(Error, 2);
        Error.MaxLines = 4;
        Error.IsVisible = false;
        layout.Children.Add(Error);
        Grid.SetRow(Actions, 3);
        Actions.Margin = new(0, 0, 8, 0);
        layout.Children.Add(Actions);
        Cancel = Ui.Button(primary == null ? "Close" : "Cancel", (_, _) => Close(false), "flat");
        Accept = Ui.Button(primary ?? "", Submit, "primary");
        Accept.IsVisible = primary != null;
        Actions.Children.Add(Cancel);
        Actions.Children.Add(Accept);
        Content = layout;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(false);
            }
            else if (e.Key == Key.Enter && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta && Accept.IsVisible && Accept.IsEffectivelyEnabled)
            {
                e.Handled = true;
                Submit(this, new RoutedEventArgs());
            }
        }, RoutingStrategies.Tunnel);
    }

    private async void Submit(object? sender, RoutedEventArgs e)
    {
        if (_saving) return;
        try
        {
            _saving = true;
            Accept.IsEnabled = false;
            if (Save != null) await Save();
            if (IsVisible) Close(true);
        }
        catch (Exception ex) { Fail(ex); }
        finally { _saving = false; Accept.IsEnabled = true; }
    }

    internal void Fail(Exception ex)
    {
        Error.Text = Ui.Error(ex);
        Error.IsVisible = true;
    }

    internal async Task<bool> OpenAsync(Window owner, Control? focus = null, CancellationToken token = default, Window? heightReference = null)
    {
        token.ThrowIfCancellationRequested();
        MaxHeight = Math.Max(300, (heightReference ?? owner).Bounds.Height - 36);
        MaxWidth = Math.Max(380, owner.Bounds.Width - 36);
        if (focus != null) Opened += (_, _) => focus.Focus();
        using var reg = token.Register(() => Dispatcher.UIThread.Post(() => { if (IsVisible) Close(false); }));
        return await ShowDialog<bool>(owner);
    }
}
