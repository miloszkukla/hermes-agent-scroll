using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Connected owners still accept /heartbeat. Its private migration is handled
    // just before ordinary slash dispatch, where the actual chat is known.
    private static bool GuideControl(ReadOnlySpan<char> line) =>
        CommandHelp.IsHelp(line) || !Matches(line, "/heartbeat") &&
            CommandHelp.Migration(line, HelpSurface.PrivateDesktop) != null;

    private HelpSurface GuideSurface(ChatViewModel chat)
    {
        if (!chat.HasComposer || !chat.CanPost || chat.Submitting || chat.Busy || chat.BrowsingInput || chat.DraftConflict ||
            chat.NeedsProviderReview || chat.WorkingElsewhere)
            return HelpSurface.History;
        if (chat.IsGroup) return HelpSurface.Group;
        if (chat.Remote || _gateway != null) return HelpSurface.ConnectedDesktop;
        return chat.RunsLocalModel ? HelpSurface.LocalDesktop : HelpSurface.PrivateDesktop;
    }

    private async Task GuideCommandAsync(ChatViewModel chat, string text, bool fromDraft)
    {
        if (chat != _current || _closing || chat.Busy || chat.Submitting || chat.DraftConflict || chat.BrowsingInput)
        {
            chat.Warning = NavigationHint;
            return;
        }
        var surface = GuideSurface(chat);
        if (CommandHelp.Migration(text, surface) is { } hint)
        {
            chat.Warning = hint;
            return;
        }
        var query = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1)?.Trim() ?? "";
        if (!CommandHelp.Valid(query) || text.Any(char.IsControl))
        {
            chat.Warning = CommandHelp.InvalidQuery;
            return;
        }
        chat.Warning = null;
        var host = _host;
        if (fromDraft && chat.Draft.Trim() == text) await RestoreCommandDraftAsync(chat, text);
        if (!_closing && _current == chat && _host == host && GuideSurface(chat) == surface)
            await BrowseGuideAsync(chat, query);
    }

    private static IReadOnlyList<GuideRow> ShortcutHelp(AgentHost host)
    {
        var entries = new List<GuideRow>();
        var names = AgentHost.ReservedBundleCommands.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var bundle in host.Bundles.List())
                Add(bundle.Slug, "Skill bundles", bundle.Description);
            foreach (var skill in host.Library.Skills.List().OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
                Add(skill.Name, "Skills", skill.Description);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            InvalidDataException or ArgumentException)
        {
            // Built-in help remains available when the local library cannot be verified.
            return [];
        }
        return entries;

        void Add(string name, string category, string detail)
        {
            if (name.Length is 0 or > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                !names.Add(name.Replace('_', '-')) || host.RedactCredentials(name) != name) return;
            var summary = host.RedactCredentials(detail);
            summary = string.Join(' ', summary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (summary.Length > 200) summary = summary[..199] + "…";
            if (summary.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                return;
            entries.Add(new("/" + name, category, summary));
        }
    }

    private async Task BrowseGuideAsync(ChatViewModel chat, string query = "")
    {
        if (_current != chat || _closing || LiveBlocksCommands(chat)) return;
        var surface = GuideSurface(chat);
        var host = _host;
        bool library = surface == HelpSurface.PrivateDesktop && !chat.HasBrowser && host.Settings.Allows(Toolset.Skills);
        var entries = DesktopGuide.BuiltIns(chat, surface).ToList();
        if (library)
        {
            var shortcuts = await Task.Run(() => ShortcutHelp(host), _lifetime.Token);
            if (_closing || _current != chat || _host != host || surface != GuideSurface(chat) || chat.HasBrowser ||
                !host.Settings.Allows(Toolset.Skills)) return;
            entries.AddRange(shortcuts);
        }
        string scope = surface switch
        {
            HelpSurface.ConnectedDesktop => "Connected chat · Owner support can vary",
            HelpSurface.LocalDesktop => "Local model",
            HelpSurface.Group => "Group chat",
            HelpSurface.History => "Keyboard reference",
            _ when chat.HasBrowser => "Public web reader",
            _ => "Private chat"
        };

        var sheet = new Sheet("Commands and shortcuts", null, 780, 660);
        var filter = Ui.Input(query, "Search by command, shortcut or description");
        var status = Ui.Label("", "muted");
        var rows = new StackPanel { Spacing = 12 };
        var results = new ScrollViewer { Content = rows, MaxHeight = 318 };
        sheet.SizeChanged += (_, e) => results.MaxHeight = Math.Max(140, e.NewSize.Height - 342);
        var buttons = Ui.Row(Filter("All", ""), Filter("Keyboard", DesktopGuide.Keyboard));
        if (library) buttons.Children.Add(Filter("Skills", "skills"));
        sheet.Form.Children.Add(Ui.Field(scope, filter));
        sheet.Form.Children.Add(buttons);
        sheet.Form.Children.Add(status);
        sheet.Form.Children.Add(results);
        filter.TextChanged += (_, _) => Render();
        Render();
        await sheet.OpenAsync(this, filter, _lifetime.Token);

        Button Filter(string name, string text) => Ui.Button(name, (_, _) =>
        {
            filter.Text = text;
            filter.Focus();
            filter.SelectAll();
        }, "flat");

        void Render()
        {
            rows.Children.Clear();
            results.Offset = default;
            string term = filter.Text?.Trim() ?? "";
            if (!CommandHelp.Valid(term))
            {
                status.Text = CommandHelp.InvalidQuery;
                return;
            }
            bool skills = CommandHelp.Skills(term);
            var visible = entries.Where(row => skills ? row.Group == "Skills" :
                term.Length == 0 ? !row.Shortcut : row.Matches(term)).ToList();
            if (!skills && CommandHelp.Alternative(term, surface, visible.Count > 0) is { } hint)
                rows.Children.Add(Ui.Label(hint, "section"));
            if (visible.Count == 0)
            {
                status.Text = rows.Children.Count > 0 ? "Command guidance" : skills ? CommandHelp.NoSkills : CommandHelp.NoResults;
                return;
            }
            const int limit = 120;
            string count = visible.Count > limit ? $"Showing {limit} of {visible.Count:N0} matches. Refine the search." :
                Ui.Quantity(visible.Count, "match", "matches");
            status.Text = $"{count}   ·   Reference only. No command runs here.";
            foreach (var group in visible.Take(limit).GroupBy(row => row.Group))
            {
                rows.Children.Add(Ui.Label(group.Key, "section"));
                foreach (var row in group)
                {
                    var name = new SelectableTextBlock
                    {
                        Text = row.Label.Length > 36 ? row.Label.Replace(" · /", "\n/", StringComparison.Ordinal) : row.Label,
                        FontFamily = Ui.Font("MonoFont"), TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 4, 0)
                    };
                    rows.Children.Add(Ui.Columns(name, Ui.Label(row.Detail)));
                }
            }
        }
    }
}
