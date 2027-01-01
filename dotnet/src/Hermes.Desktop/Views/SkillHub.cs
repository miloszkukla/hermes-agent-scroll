using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.SkillHub;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    internal async Task SkillHubAsync(string? query = null, OfficialSkillHub? fixture = null)
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to install local skills.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        var catalog = _host.Library.Skills;
        var home = _host.Profile.Home;
        using var hub = fixture ?? await Task.Run(() => new OfficialSkillHub(catalog, home), token);
        var skills = await Task.Run(() => hub.Search(), token);
        var sheet = new Sheet("Skills Hub", null, 830, 740);
        var search = Ui.Input(query, "Search by name, topic or tag");
        var categories = new ComboBox();
        var summary = Ui.Label("", "signal");
        var feedback = Ui.Label("", "muted");
        var list = new StackPanel { Spacing = 16 };
        int offset = 0;
        const int pageSize = 12;
        var previous = new Button { Content = "Previous" };
        var next = new Button { Content = "Next" };
        var refresh = new Button { Content = "Refresh online", Classes = { "outline" } };
        Task? active = null;
        previous.Click += (_, _) => { offset -= pageSize; ShowPage(); };
        next.Click += (_, _) => { offset += pageSize; ShowPage(); };
        refresh.Click += (_, _) => Start(null);
        sheet.Form.Children.Add(Ui.Label(
            "Browse the catalog offline. Refresh contacts Nous Research. Download preview reads files from GitHub. Review every file before installing.", "muted"));
        sheet.Form.Children.Add(Ui.Columns(search, categories, "*,245"));
        sheet.Form.Children.Add(Ui.Columns(summary, Ui.Row(previous, next), "*,Auto"));
        sheet.Form.Children.Add(feedback);
        sheet.Form.Children.Add(list);
        sheet.Actions.Children.Insert(0, refresh);
        void Reload()
        {
            var selected = categories.SelectedItem as string;
            var options = skills.Select(s => s.Category).Distinct().Order().Prepend("All categories").ToArray();
            categories.ItemsSource = options;
            categories.SelectedIndex = Math.Max(0, Array.IndexOf(options, selected));
            ShowPage(true);
        }

        void ShowPage(bool reset = false)
        {
            if (reset) offset = 0;
            var term = search.Text?.Trim() ?? "";
            var category = categories.SelectedIndex > 0 ? (string?)categories.SelectedItem : null;
            bool Match(string field) => field.Contains(term, StringComparison.OrdinalIgnoreCase);
            var results = skills.Where(s => (category == null || s.Category == category) &&
                (Match(s.Identifier) || Match(s.Description) || s.Tags.Any(Match))).ToArray();
            list.Children.Clear();
            if (offset >= results.Length || offset < 0) offset = 0;
            previous.IsEnabled = offset > 0;
            next.IsEnabled = offset + pageSize < results.Length;
            previous.IsVisible = next.IsVisible = results.Length > pageSize;
            summary.Text = results.Length switch
            {
                0 => "NO MATCHING SKILLS",
                1 => "1 SKILL",
                <= pageSize => $"{results.Length} SKILLS",
                _ => $"{offset + 1}–{Math.Min(offset + pageSize, results.Length)}  OF  {results.Length}  SKILLS"
            };
            foreach (var skill in results.Skip(offset).Take(pageSize))
            {
                var info = new StackPanel { Spacing = 5 };
                info.Children.Add(Ui.Label(skill.Category.ToUpperInvariant(), "signal"));
                info.Children.Add(Ui.Label(skill.Name, "section"));
                var description = Ui.Label(skill.Description, "muted");
                description.MaxLines = 3;
                description.TextTrimming = TextTrimming.CharacterEllipsis;
                info.Children.Add(description);
                var download = Ui.Button(skill.Installed ? "Installed" : skill.CanPreview ? "Download preview" : "Unavailable",
                    (_, _) => Start(skill), "outline");
                download.IsEnabled = skill.CanPreview;
                download.VerticalAlignment = VerticalAlignment.Center;
                if (!skill.CanPreview && skill.UnavailableReason != null)
                    info.Children.Add(Ui.Label(skill.UnavailableReason, "muted"));
                list.Children.Add(Ui.Columns(info, download, "*,Auto"));
            }
        }

        void Start(HubSkill? selected)
        {
            if (active is { IsCompleted: false }) return;
            active = LoadAsync(selected);
        }

        async Task LoadAsync(HubSkill? selected)
        {
            sheet.Form.IsEnabled = refresh.IsEnabled = false;
            sheet.Error.IsVisible = false;
            feedback.IsVisible = true;
            try
            {
                if (selected == null)
                {
                    feedback.Text = "Refreshing the official catalog…";
                    var count = await hub.RefreshAsync(token);
                    feedback.Text = $"Updated the catalog with {count} skills.";
                }
                else
                {
                    feedback.Text = $"Reading {selected.Name} from GitHub…";
                    var preview = await Task.Run(() => hub.PreviewAsync(selected.Identifier, token), token);
                    if (token.IsCancellationRequested || !sheet.IsVisible) return;
                    if (!await hub.InstallAsync(preview, ReviewAsync, token))
                    {
                        feedback.IsVisible = false;
                        return;
                    }
                    feedback.Text = Status.Text = $"Installed {selected.Name} in {_host.Profile.Name}.";
                }
                skills = await Task.Run(() => hub.Search(), token);
                if (!token.IsCancellationRequested) Reload();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { feedback.IsVisible = false; sheet.Fail(ex); }
            finally { sheet.Form.IsEnabled = refresh.IsEnabled = true; }
        }

        async Task<bool> ReviewAsync(HubPreview preview, CancellationToken cancellationToken)
        {
            var review = new Sheet("Review skill", "Install skill", 790, 710);
            review.Form.Children.Add(new SelectableTextBlock { Text = preview.Overview, TextWrapping = TextWrapping.Wrap });
            AddSkillFiles(review, preview.Files);
            return await review.OpenAsync(sheet, review.Cancel, cancellationToken);
        }

        feedback.IsVisible = false;
        Reload();
        search.TextChanged += (_, _) => ShowPage(true);
        categories.SelectionChanged += (_, _) => ShowPage(true);
        try { await sheet.OpenAsync(this, search, token); }
        finally
        {
            lifetime.Cancel();
            if (active != null) await active;
        }
    }
}
