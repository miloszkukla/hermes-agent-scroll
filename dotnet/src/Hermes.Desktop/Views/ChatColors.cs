using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private Dictionary<string, ChatTint> _chatTints = [];

    private void UpdateTabColors(Dictionary<string, ChatTint> next)
    {
        bool changed = _tabs.Any(tab => tab.Session is { } id && _chatTints.GetValueOrDefault(id) != next.GetValueOrDefault(id));
        _chatTints = next;
        if (changed) RenderTabs();
    }

    private static Border ColorMark(ChatTint tint, bool sample = false)
    {
        var mark = new Border
        {
            Width = sample ? 16 : 5, Height = 16, CornerRadius = new(sample ? 8 : 2),
            VerticalAlignment = VerticalAlignment.Center, BorderThickness = new(0.5), Background = tint.Ink
        };
        mark.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("Dim"));
        ToolTip.SetTip(mark, tint.Description);
        AutomationProperties.SetName(mark, tint.Description);
        return mark;
    }

    internal void AddColorAction(List<(string, Action)> actions, SessionInfo row)
    {
        if (_gateway != null || row.ApiManaged) return;
        var host = _host;
        actions.Add(("Chat color", () => Run(async () =>
        {
            if (_closing || _host != host || _gateway != null) return;
            var colors = host.Store.ChatColors([row.Id]);
            if (!colors.TryGetValue(row.Id, out var review) || review.CreatedAt != row.CreatedAt || review.Archived != row.Archived)
                throw new InvalidOperationException("The chat changed. Reopen its actions.");
            await EditColorAsync(this, host, review, row.Title);
        })));
    }

    private async Task<bool> EditColorAsync(Window owner, AgentHost host, ColorReview review, string title)
    {
        if (_closing || _host != host || _gateway != null) return false;
        var sheet = new Sheet(review.IsProject ? "Project color" : "Chat color", "Apply", 514, 454);
        sheet.Form.Spacing = 12;
        var name = Ui.Label(title, "section");
        name.MaxLines = 2;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        sheet.Form.Children.Add(name);
        var swatches = new WrapPanel { ItemWidth = 136, ItemHeight = 38 };
        var group = Guid.NewGuid().ToString("N");
        ChatColor? selected = review.Choice;
        RadioButton? focus = null;
        RadioButton Option(string label, ChatColor? value)
        {
            var option = new RadioButton
            {
                GroupName = group, IsChecked = selected == value,
                Content = value is { } color ? Ui.Row(ColorMark(new(color, review.IsProject), true), Ui.Label(label)) : label
            };
            AutomationProperties.SetName(option, label);
            if (option.IsChecked == true) focus = option;
            option.IsCheckedChanged += (_, _) => { if (option.IsChecked == true) selected = value; };
            return option;
        }

        foreach (var color in Enum.GetValues<ChatColor>()) swatches.Children.Add(Option(color.ToString(), color));
        sheet.Form.Children.Add(swatches);
        string clear = review.IsProject ? "No project color" : review.Inherited is { } inherited
            ? $"Use project color · {inherited}" : "No override · follow project color";
        sheet.Form.Children.Add(Option(clear, null));
        sheet.Form.Children.Add(Ui.Label(review.IsProject
            ? "Applies to chats in this project without a chat color."
            : "A chat color follows this chat even if you change folders.", "muted"));
        sheet.Save = () =>
        {
            if (_closing || _host != host || _gateway != null)
                throw new InvalidOperationException("Return to the original profile to change colors.");
            host.Store.SetColor(review, selected);
            return Task.CompletedTask;
        };
        if (!await sheet.OpenAsync(owner, focus, _lifetime.Token) || _closing || _host != host || _gateway != null)
            return false;
        await RefreshAsync();
        return true;
    }
}
