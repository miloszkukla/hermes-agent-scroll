using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Hermes.Routines;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Inbox(object? sender, RoutedEventArgs e) => Run(InboxAsync);

    private void RefreshUnread()
    {
        try
        {
            int count = _host.Routines.UnreadCount();
            _unreadReports = count;
            InboxUnread.IsVisible = count > 0;
            ToolTip.SetTip(InboxButton, count == 0 ? "Routine inbox" : $"Routine inbox  ·  {count:N0} unread");
        }
        catch (Exception ex)
        {
            InboxUnread.IsVisible = false;
            _unreadReports = 0;
            ToolTip.SetTip(InboxButton, "Routine inbox unavailable. " + Ui.Error(ex));
        }
        UpdateTray();
    }

    internal async Task InboxAsync()
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to read the local routine inbox.");
        var host = _host;
        var scheduler = host.Routines;
        var sheet = new Sheet("Routine inbox", null, 805, 730);
        var query = Ui.Input(null, "Search results and routine names");
        query.MaxLength = 256;
        var unread = new CheckBox { Content = "Unread only" };
        var statuses = new ComboBox
        {
            ItemsSource = new[] { "All results", "Succeeded", "Failed", "Interrupted", "Cancelled" },
            SelectedIndex = 0
        };
        var results = new StackPanel { Spacing = 18 };
        var summary = Ui.Label("", "signal");
        const int pageSize = 25;
        int offset = 0;
        string? open = null;
        var previous = new Button { Content = "Previous", Classes = { "flat" } };
        var next = new Button { Content = "Next", Classes = { "flat" } };
        var markAll = new Button { Content = "Mark all read", Classes = { "outline" } };
        var refresh = new Button { Content = "Refresh", Classes = { "flat" } };
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        sheet.Form.Children.Add(Ui.Label("Reports and errors from this agent’s routines. Open a result to read it or continue the original chat.", "muted"));
        sheet.Form.Children.Add(Ui.Columns(query, Ui.Row(statuses, unread), "*,Auto"));
        sheet.Form.Children.Add(Ui.Columns(summary, Ui.Row(previous, next), "*,Auto"));
        sheet.Form.Children.Add(results);
        sheet.Actions.Children.Insert(0, markAll);
        sheet.Actions.Children.Insert(1, refresh);

        void Refresh(bool reset = false)
        {
            debounce.Stop();
            try
            {
                sheet.Error.IsVisible = false;
                if (reset) offset = 0;
                RoutineRunStatus? status = statuses.SelectedIndex > 0
                    ? Enum.Parse<RoutineRunStatus>((string)statuses.SelectedItem!) : null;
                IReadOnlyList<RoutineRun> page;
                do
                {
                    page = scheduler.Inbox(unread.IsChecked == true, status: status,
                        limit: pageSize + 1, offset: offset, query: query.Text);
                    if (page.Count > 0 || offset == 0) break;
                    offset = Math.Max(0, offset - pageSize);
                } while (true);
                int count = scheduler.UnreadCount();
                RefreshUnread();
                summary.Text = $"{count:N0} UNREAD" + (offset > 0 || page.Count > pageSize
                    ? $"    ·    {offset + 1}–{offset + Math.Min(page.Count, pageSize)}" : "");
                markAll.IsEnabled = count > 0;
                markAll.IsVisible = status == null && string.IsNullOrWhiteSpace(query.Text);
                previous.IsVisible = next.IsVisible = offset > 0 || page.Count > pageSize;
                previous.IsEnabled = offset > 0;
                next.IsEnabled = page.Count > pageSize;
                results.Children.Clear();
                foreach (var item in page.Take(pageSize))
                {
                    var info = new StackPanel { Spacing = 6 };
                    var state = item.Status == RoutineRunStatus.Succeeded ? "COMPLETED" : item.Status.ToString().ToUpperInvariant();
                    info.Children.Add(Ui.Label((item.Unread ? "UNREAD   ·   " : "") +
                        $"{state}   ·   {item.FinishedAt?.ToLocalTime():g}", "signal"));
                    info.Children.Add(Ui.Label(TitleFor(item), "section"));
                    string text = item.Error ?? item.Output ?? "No output was recorded.";
                    var preview = Ui.Label(string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                        .TrimStart('#', ' '), "muted");
                    preview.MaxLines = 2;
                    preview.TextTrimming = TextTrimming.CharacterEllipsis;
                    info.Children.Add(preview);
                    var read = Ui.Button("View result", async (_, _) =>
                    {
                        try { await ViewAsync(item.Id); }
                        catch (Exception ex) { sheet.Fail(ex); }
                    }, item.Unread ? "outline" : "flat");
                    var toggle = Ui.Button(item.Unread ? "Mark read" : "Mark unread", (_, _) =>
                    {
                        try { scheduler.MarkRead(item.Id, item.Unread); Refresh(); }
                        catch (Exception ex) { sheet.Fail(ex); }
                    }, "flat");
                    var buttons = new StackPanel { Spacing = 4, Children = { read, toggle } };
                    results.Children.Add(Ui.Columns(info, buttons, "*,Auto"));
                }
                if (page.Count == 0)
                    results.Children.Add(Ui.Label(unread.IsChecked == true || status != null || !string.IsNullOrWhiteSpace(query.Text)
                        ? "No matching results." : "No results yet. A completed routine will appear here unless its reply is silent.", "muted"));
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }

        static string TitleFor(RoutineRun item) => item.RoutineName.Length == 0 ? "Routine result" : item.RoutineName;

        async Task ViewAsync(string runId)
        {
            var item = scheduler.GetInboxItem(runId);
            if (item == null) { Refresh(); return; }
            var view = new Sheet("Routine result", null, 720, 660);
            view.Form.Children.Add(Ui.Label(TitleFor(item), "section"));
            view.Form.Children.Add(Ui.Label($"{item.Status}   ·   {item.FinishedAt?.ToLocalTime():f}" +
                (item.Manual ? "   ·   Manual run" : ""), "signal"));
            if (item.Error != null) view.Form.Children.Add(Ui.Label(item.Error, "error"));
            if (item.Output is { } output)
                view.Form.Children.Add(new SelectableTextBlock { Text = output, TextWrapping = TextWrapping.Wrap });
            if (item.SessionId is { } id && host.Store.Get(id) is { Archived: false } row && row.Id == id)
            {
                view.Actions.Children.Insert(0, Ui.Button("Open chat", (_, _) =>
                {
                    try
                    {
                        var live = scheduler.GetInboxItem(runId);
                        if (live?.SessionId != id || host.Store.Get(id) is not { Archived: false } current || current.Id != id)
                            throw new InvalidOperationException("The original chat or routine has been removed.");
                        open = id;
                        view.Close(true);
                    }
                    catch (Exception ex) { view.Fail(ex); }
                }, "primary"));
            }
            else view.Form.Children.Add(Ui.Label("The original chat is unavailable.", "muted"));
            if (!scheduler.MarkRead(runId)) { Refresh(); return; }
            await view.OpenAsync(sheet, token: _lifetime.Token);
            if (open != null) sheet.Close(true);
            else Refresh();
        }

        previous.Click += (_, _) => { offset = Math.Max(0, offset - pageSize); Refresh(); };
        next.Click += (_, _) => { offset += pageSize; Refresh(); };
        query.TextChanged += (_, _) => { debounce.Stop(); debounce.Start(); };
        debounce.Tick += (_, _) => Refresh(true);
        statuses.SelectionChanged += (_, _) => Refresh(true);
        unread.IsCheckedChanged += (_, _) => Refresh(true);
        markAll.Click += (_, _) =>
        {
            try { scheduler.MarkAllRead(); Refresh(true); }
            catch (Exception ex) { sheet.Fail(ex); }
        };
        refresh.Click += (_, _) => Refresh(true);
        Refresh();
        try { await sheet.OpenAsync(this, query, _lifetime.Token); }
        finally { debounce.Stop(); }
        if (_host != host || _gateway != null || _closing) return;
        RefreshUnread();
        if (open != null) await OpenAsync(open);
    }
}
