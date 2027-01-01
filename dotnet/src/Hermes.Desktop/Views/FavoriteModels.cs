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
    private sealed record ModelRow(string Id, bool Favorite, bool Hidden, bool Manual, bool Current);

    private Button? FavoriteButton(Sheet owner, ChatViewModel chat, TextBox model, bool review,
        Action<FavoritePick> select, out Func<CancellationToken, Task>? discover)
    {
        discover = null;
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
        discover = async timeout =>
        {
            EnsureCurrent();
            var ids = await source.DiscoverAsync(timeout);
            if (ids.Count == 0) throw new InvalidOperationException("The provider returned no models.");
            if (owner.IsVisible && !token.IsCancellationRequested) await BrowseAsync(ids);
        };
        return Ui.Button("Favorites", async (_, _) =>
        {
            try { await BrowseAsync(null); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (owner.IsVisible) owner.Fail(ex); }
        }, "outline");

        async Task BrowseAsync(IReadOnlyList<string>? catalog)
        {
            EnsureCurrent();
            var active = id == null ? previous ?? host.Settings.Model : host.ReviewProvider(id).SuggestedModel;
            var candidates = source.Candidates([model.Text?.Trim() ?? "", active, host.Settings.Model]);
            var picked = await BrowseModelsAsync(owner, source, candidates, review, EnsureCurrent, token, active, catalog);
            if (picked == null) return;
            EnsureCurrent();
            source.CheckSelection(picked);
            select(new FavoritePick(source, picked));
        }

        void EnsureCurrent()
        {
            if (!owner.IsVisible || !Current()) throw new InvalidOperationException(ModelControlHint);
        }
    }

    private async Task<string?> BrowseModelsAsync(Sheet owner, AgentHost.FavoriteModels source,
        string[] candidates, bool review, Action ensureCurrent, CancellationToken token, string active,
        IReadOnlyList<string>? catalog)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var title = catalog == null ? "Favorite models" : "Choose model";
        var sheet = new Sheet(title, review ? "Review for this chat" : "Select", 620, 624);
        sheet.Form.Spacing = 6;
        var filter = Ui.Input("", "Filter models");
        var only = new CheckBox { Content = "Favorites only" };
        var summary = Ui.Label("", "muted");
        var saved = source.Read();
        var visibility = source.Visibility();
        visibility.Populate(candidates.Concat(saved), catalog ?? []);
        var rows = new ListBox { Height = Math.Clamp(Bounds.Height - 322, 100, 338) };
        AutomationProperties.SetName(rows, "Models on this provider");
        string? selected = null;
        bool loading = false;
        var hidden = new Avalonia.Controls.Primitives.ToggleButton { Content = "Show hidden" };
        ToolTip.SetTip(hidden, "Include hidden IDs without changing the saved list. Search always includes them.");
        var edit = new Button { Content = "Edit", Classes = { "outline" }, VerticalAlignment = VerticalAlignment.Center };
        var add = new Button { Content = "Add ID", Classes = { "outline" }, VerticalAlignment = VerticalAlignment.Center };
        VisibilityMenu(sheet, edit, show => Change(() => visibility.SetAll(show)),
            () => Change(visibility.Reset), lifetime.Token);
        add.Click += (_, _) =>
        {
            var id = filter.Text?.Trim() ?? "";
            Change(() => visibility.Add(id), id);
        };
        ToolTip.SetTip(add, "Save this ID in the current profile for this provider. No request or model change.");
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
            var actions = VisibilityActions(entry, () => HideOrShow(entry),
                () => Change(() => visibility.Remove(entry.Id), entry.Id));
            return Ui.Columns(Ui.Columns(star, label, "Auto,*"), actions, "*,Auto");
        });

        var load = Ui.Button("Load models", async (sender, _) =>
        {
            if (loading) return;
            var button = (Button)sender!;
            loading = true;
            edit.IsEnabled = add.IsEnabled = false;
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
                visibility.Populate(candidates.Concat(saved), ids);
                catalog = ids;
            }
            catch (Exception)
            {
                if (sheet.IsVisible && !lifetime.IsCancellationRequested)
                    sheet.Fail(new InvalidOperationException("No usable models were returned. Check the provider or enter an ID manually."));
            }
            finally
            {
                loading = false;
                edit.IsEnabled = add.IsEnabled = true;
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
        sheet.Form.Children.Add(Ui.Columns(caption, summary, "*,Auto"));
        sheet.Form.Children.Add(Ui.Columns(filter, load, "*,Auto"));
        var options = new Panel { Children = { edit, add } };
        sheet.Form.Children.Add(Ui.Columns(Ui.Row(only, hidden), options, "*,Auto"));
        sheet.Form.Children.Add(rows);
        ToolTip.SetTip(filter, "↑ and ↓ select a model. Alt+H changes visibility and Shift+Enter toggles its star. Add ID saves a new ID.");
        filter.TextChanged += (_, _) => Refresh();
        only.IsCheckedChanged += (_, _) => Refresh();
        hidden.IsCheckedChanged += (_, _) => Refresh();
        sheet.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!(filter.IsKeyboardFocusWithin || rows.IsKeyboardFocusWithin)) return;
            if (e.Key == Key.H && e.KeyModifiers == KeyModifiers.Alt)
            {
                e.Handled = true;
                if (e.Source is Button { Tag: ModelRow focused }) HideOrShow(focused);
                else if (rows.SelectedItem is ModelRow entry) HideOrShow(entry);
            }
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Shift)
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
        try { return await sheet.OpenAsync(owner, filter, token, heightReference: this) ? selected : null; }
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
                visibility.Populate(candidates.Concat(saved), catalog ?? []);
                sheet.Error.IsVisible = false;
                Refresh(entry.Id);
                filter.Focus();
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }

        void HideOrShow(ModelRow row) => Change(() => visibility.Set(row.Id, row.Hidden), row.Id);

        void Change(Action apply, string? keep = null)
        {
            if (loading || !sheet.IsVisible || lifetime.IsCancellationRequested) return;
            try
            {
                ensureCurrent();
                apply();
                sheet.Error.IsVisible = false;
                Refresh(keep);
                filter.Focus();
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }

        void Refresh(string? keep = null)
        {
            var query = filter.Text?.Trim() ?? "";
            var visible = VisibleModels(visibility, saved, active, query, only.IsChecked == true, hidden.IsChecked == true);
            add.IsVisible = query != "" && only.IsChecked != true && visible.Length == 0;
            edit.IsVisible = !add.IsVisible;
            var previous = rows.SelectedIndex;
            rows.ItemsSource = visible;
            int index = keep == null ? 0 : Array.FindIndex(visible, r => r.Id == keep);
            rows.SelectedIndex = visible.Length == 0 ? -1 : Math.Clamp(index < 0 ? previous : index, 0, visible.Length - 1);
            if (rows.SelectedIndex >= 0) rows.ScrollIntoView(rows.SelectedIndex);
            sheet.Accept.IsEnabled = !loading && visible.Length != 0;
            summary.Text = visible.Length == 0 ? "No matches" : $"{visible.Length:N0} of {visibility.Models.Count:N0}";
        }
    }
}
