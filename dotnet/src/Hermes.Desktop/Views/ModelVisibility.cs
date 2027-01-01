using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using VisibilityList = Hermes.Application.AgentHost.FavoriteModels.ModelVisibility;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static ModelRow[] VisibleModels(VisibilityList visibility, string[] saved,
        string active, string query, bool onlyFavorites, bool showHidden)
    {
        // Search all known IDs, including hidden ones. The active choice and stars
        // stay reachable without a search, even if an operator hides the whole list.
        var favorites = saved.ToHashSet(StringComparer.Ordinal);
        var choices = onlyFavorites ? saved : saved.Union(visibility.Models, StringComparer.Ordinal);
        var rows = new List<ModelRow>();
        foreach (var id in choices)
        {
            if (!id.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            bool hidden = visibility.IsHidden(id);
            bool favorite = favorites.Contains(id);
            if (hidden && !showHidden && query.Length == 0 && !favorite && id != active) continue;
            rows.Add(new(id, favorite, hidden, visibility.IsManual(id), id == active));
        }
        return rows.ToArray();
    }

    private static Control VisibilityActions(ModelRow row, Action toggle, Action remove)
    {
        var eye = new ToggleButton
        {
            IsChecked = row.Hidden,
            Content = new SymbolIcon { Symbol = row.Hidden ? Symbol.EyeOff : Symbol.Eye, FontSize = 17 },
            Padding = new Thickness(6),
            Tag = row
        };
        var action = row.Hidden ? "Show model" : "Hide model";
        AutomationProperties.SetName(eye, action + " · " + row.Id);
        var note = row.Current ? "The current model stays listed." :
            row.Favorite ? "Favorites stay listed." : "Search also finds hidden IDs.";
        ToolTip.SetTip(eye, $"{action}  ·  Alt+H\n{note}");
        eye.Click += (_, e) =>
        {
            e.Handled = true;
            eye.IsChecked = row.Hidden;
            toggle();
        };
        if (!row.Manual) return eye;
        var forget = Ui.Button("", (_, e) => { e.Handled = true; remove(); }, "flat");
        forget.Tag = row;
        forget.Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 15 };
        forget.Padding = new Thickness(6);
        ToolTip.SetTip(forget, "Forget manual ID. Keep any star and the current chat.");
        AutomationProperties.SetName(forget, "Forget manual ID · " + row.Id);
        return Ui.Row(eye, forget);
    }

    private static void VisibilityMenu(Sheet owner, Button button, Action<bool> setAll, Action reset, CancellationToken token)
    {
        var menu = new MenuFlyout();
        var show = new MenuItem { Header = "Show all models" };
        var hide = new MenuItem { Header = "Hide all models" };
        var defaults = new MenuItem { Header = "Reset visibility…" };
        show.Click += (_, _) => setAll(true);
        hide.Click += (_, _) => setAll(false);
        defaults.Click += async (_, _) =>
        {
            try
            {
                var confirm = new Sheet("Reset model visibility?", "Reset visibility", 480, 300);
                confirm.Form.Children.Add(Ui.Label("Return to the first 50 models on this provider. Keep manual IDs, favorites and the current model."));
                if (await confirm.OpenAsync(owner, confirm.Cancel, token) && owner.IsVisible) reset();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (owner.IsVisible) owner.Fail(ex); }
        };
        menu.Items.Add(show);
        menu.Items.Add(hide);
        menu.Items.Add(defaults);
        button.Flyout = menu;
        ToolTip.SetTip(button, "Change visibility for this provider. Favorites and the active model stay listed.");
        AutomationProperties.SetName(button, "Edit model visibility");
    }
}
