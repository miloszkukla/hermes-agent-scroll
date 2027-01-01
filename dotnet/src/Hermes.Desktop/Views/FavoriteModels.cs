using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record FavoritePick(AgentHost.FavoriteModels Source, string Model);
    private sealed record ModelRow(string Id, bool Favorite);

    private Button? FavoriteButton(Sheet owner, ChatViewModel chat, TextBox model, bool review,
        Action<FavoritePick> select)
    {
        var host = _host;
        var id = chat.Id;
        var previous = chat.Model;
        var draft = chat.Draft;
        var token = _lifetime.Token;
        bool Current() => CanManageProfile(chat, host) && !token.IsCancellationRequested && chat.Id == id &&
            chat.Draft == draft && (!review || !chat.Submitting) &&
            chat.Model == previous && !chat.DraftConflict && !chat.ApiManaged && !chat.HasBrowser &&
            !chat.WorkingElsewhere && chat.LocalQueue.Count == 0 && !chat.Removed;
        if (!Current() || host.OpenFavoriteModels() is not { } source) return null;
        return Ui.Button("Favorites", async (_, _) =>
        {
            try
            {
                EnsureCurrent();
                var candidates = source.Candidates([model.Text?.Trim() ?? "", host.Settings.Model]);
                var picked = await BrowseModelsAsync(owner, source, candidates, review, EnsureCurrent, token);
                if (picked == null) return;
                EnsureCurrent();
                source.CheckSelection(picked);
                select(new FavoritePick(source, picked));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (owner.IsVisible) owner.Fail(ex); }
        }, "outline");

        void EnsureCurrent()
        {
            if (!owner.IsVisible || !Current()) throw new InvalidOperationException(ModelControlHint);
        }
    }

    private static async Task<string?> BrowseModelsAsync(Sheet owner, AgentHost.FavoriteModels source,
        string[] candidates, bool review, Action ensureCurrent, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sheet = new Sheet("Favorite models", review ? "Review for this chat" : "Select", 620, 560);
        sheet.Form.Spacing = 6;
        var filter = Ui.Input("", "Filter models");
        var only = new CheckBox { Content = "Favorites only" };
        var summary = Ui.Label("", "muted");
        var saved = source.Read();
        var rows = new ListBox { Height = Math.Clamp(owner.Bounds.Height - 322, 106, 228) };
        AutomationProperties.SetName(rows, "Models on this provider");
        string? selected = null;
        bool loading = false;
        rows.ItemTemplate = new FuncDataTemplate<ModelRow>((entry, _) =>
        {
            // Avalonia can clear the template's item while recycling a virtualized row.
            if (entry == null) return null;
            string hint = entry.Favorite ? "Remove from favorites" : "Add to favorites";
            var star = new Avalonia.Controls.Primitives.ToggleButton { IsChecked = entry.Favorite, Tag = entry };
            star.Click += (_, e) =>
            {
                e.Handled = true;
                Toggle(entry);
                star.IsChecked = saved.Contains(entry.Id);
            };
            star.Content = new SymbolIcon
            {
                Symbol = Symbol.Star, FontSize = 17,
                IconVariant = entry.Favorite ? IconVariant.Filled : IconVariant.Regular
            };
            star.Padding = new Thickness(6);
            ToolTip.SetTip(star, hint + "  ·  Shift+Enter");
            AutomationProperties.SetName(star, hint + " · " + entry.Id);
            var label = Ui.Label(entry.Id);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.MaxLines = 2;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(label, entry.Id);
            label.PointerPressed += (_, e) =>
            {
                if (e.KeyModifiers != KeyModifiers.Shift || !e.GetCurrentPoint(label).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                Toggle(entry);
            };
            label.DoubleTapped += (_, e) =>
            {
                e.Handled = true;
                if (!loading) { rows.SelectedItem = entry; Select(); }
            };
            return Ui.Columns(star, label, "Auto,*");
        });

        var load = Ui.Button("Load models", async (sender, _) =>
        {
            if (loading) return;
            var button = (Button)sender!;
            loading = true;
            button.IsEnabled = rows.IsEnabled = sheet.Accept.IsEnabled = false;
            sheet.Error.IsVisible = false;
            button.Content = "Loading…";
            try
            {
                ensureCurrent();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var ids = await source.DiscoverAsync(timeout.Token);
                if (!sheet.IsVisible || lifetime.IsCancellationRequested) return;
                ensureCurrent();
                var choices = source.Candidates(ids);
                if (choices.Length == 0) throw new InvalidDataException();
                candidates = [.. candidates.Union(choices, StringComparer.Ordinal)];
            }
            catch (Exception)
            {
                if (sheet.IsVisible && !lifetime.IsCancellationRequested)
                    sheet.Fail(new InvalidOperationException("No usable models were returned. Check the provider or enter an ID manually."));
            }
            finally
            {
                loading = false;
                button.IsEnabled = rows.IsEnabled = true;
                button.Content = "Load models";
                if (sheet.IsVisible) Refresh();
            }
        }, "outline");
        var caption = Ui.Label(source.Caption(), "muted");
        caption.MaxLines = 1;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(caption, caption.Text);
        ToolTip.SetTip(load, "Request this provider’s model list. Saved IDs may no longer be available.");
        sheet.Form.Children.Add(caption);
        sheet.Form.Children.Add(Ui.Columns(filter, load, "*,Auto"));
        sheet.Form.Children.Add(Ui.Columns(summary, only, "*,Auto"));
        sheet.Form.Children.Add(rows);
        ToolTip.SetTip(filter, "Use ↑ and ↓ to select a model. Shift+Enter toggles its star.");
        filter.TextChanged += (_, _) => Refresh();
        only.IsCheckedChanged += (_, _) => Refresh();
        sheet.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!(filter.IsKeyboardFocusWithin || rows.IsKeyboardFocusWithin)) return;
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Shift)
            {
                e.Handled = true;
                if (e.Source is Button { Tag: ModelRow focused }) Toggle(focused);
                else if (rows.SelectedItem is ModelRow entry) Toggle(entry);
            }
            else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Enter && e.Source is not Button)
            {
                e.Handled = true;
                Select();
            }
            else if (e.KeyModifiers == KeyModifiers.None && filter.IsKeyboardFocusWithin &&
                e.Key is Key.Up or Key.Down && rows.ItemCount > 0)
            {
                e.Handled = true;
                rows.SelectedIndex = Math.Clamp(rows.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, rows.ItemCount - 1);
                rows.ScrollIntoView(rows.SelectedIndex);
            }
        }, RoutingStrategies.Tunnel);
        sheet.Save = () =>
        {
            ensureCurrent();
            if (loading || rows.SelectedItem is not ModelRow entry) throw new InvalidOperationException("Select a model.");
            source.CheckSelection(entry.Id);
            selected = entry.Id;
            return Task.CompletedTask;
        };
        Refresh();
        try { return await sheet.OpenAsync(owner, filter, token) ? selected : null; }
        finally { await lifetime.CancelAsync(); }

        void Select()
        {
            if (sheet.Accept.IsEnabled) sheet.Accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        void Toggle(ModelRow entry)
        {
            if (loading) return;
            try
            {
                ensureCurrent();
                saved = source.Set(entry.Id, !entry.Favorite);
                sheet.Error.IsVisible = false;
                Refresh(entry.Id);
                filter.Focus();
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }

        void Refresh(string? keep = null)
        {
            var query = filter.Text?.Trim() ?? "";
            var favorites = saved.ToHashSet(StringComparer.Ordinal);
            var choices = only.IsChecked == true ? saved : saved.Union(candidates, StringComparer.Ordinal);
            var visible = choices.Where(id => id.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(id => new ModelRow(id, favorites.Contains(id))).ToArray();
            rows.ItemsSource = visible;
            rows.SelectedIndex = visible.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(visible, r => r.Id == keep));
            if (rows.SelectedIndex >= 0) rows.ScrollIntoView(rows.SelectedIndex);
            sheet.Accept.IsEnabled = !loading && visible.Length != 0;
            summary.Text = visible.Length == 0 ? "No matching models." :
                Ui.Quantity(visible.Length, "model") + "  ·  " + Ui.Quantity(visible.Count(row => row.Favorite), "favorite");
        }
    }
}
