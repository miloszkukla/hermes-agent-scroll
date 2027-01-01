using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Numbers refer to exactly the rows that were displayed, even if a different chat moves to the top.
    private ChatPick[]? _resumeList;

    private sealed record ChatPick(SessionChoice? Local, GatewaySession? Connected)
    {
        internal string Id => Local?.Id ?? Connected!.Id;
        internal string Title => Local?.Title ?? Connected!.Title;
        internal string? Model => Local?.Model ?? Connected?.Model;
        internal string? Workspace => Local?.Workspace ?? Connected?.Cwd;
        internal DateTimeOffset Time => Local?.UpdatedAt ?? Connected!.LastActiveAt;
        internal int Messages => Local?.MessageCount ?? Connected!.MessageCount;
    }

    private async Task<bool> ResumeChatAsync(string argument, Func<bool> current, CancellationToken token)
    {
        var host = _host;
        var client = _gateway;
        var fields = argument.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string verb = fields.Length == 0 ? "" : fields[0].ToLowerInvariant();
        ChatPick? selected;
        if (verb is "search" or "--search" || fields.Length <= 1 && verb is "" or "all" or "full")
        {
            selected = await BrowseChatsAsync(fields.Length > 1 ? fields[1] : "",
                verb is "all" or "full" ? 32 : 10, current, token);
        }
        else if (argument.Length < 32 && argument.All(char.IsAsciiDigit))
        {
            var list = _resumeList;
            _resumeList = null;
            if (list == null || !int.TryParse(argument, out int number) || number < 1 || number > list.Length)
                throw new ArgumentException("Open /resume first and use a number from the displayed list.");
            selected = list[number - 1];
        }
        else if (client == null)
        {
            selected = new(await Task.Run(() => host.Sessions.Resolve(argument), token), null);
        }
        else if (argument.Equals("latest", StringComparison.OrdinalIgnoreCase))
        {
            var latest = await client.BrowseAsync(limit: 1, cancellationToken: token);
            selected = new(null, latest.Sessions.FirstOrDefault() ?? throw new KeyNotFoundException("No recent gateway sessions."));
        }
        else selected = new(null, await client.ResolveSessionAsync(argument, token) ??
            throw new KeyNotFoundException("The gateway did not find that session. Browse with /resume."));
        if (selected == null || !current()) return false;
        _resumeList = null;
        if (selected.Local != null)
        {
            await OpenAsync(selected.Id, selected.Local);
            return !_closing && _host == host && _gateway == null && _current.Id == selected.Id;
        }
        if (client == null || selected.Connected == null)
            throw new InvalidOperationException("The connection changed. Open the list again.");
        int request = ++_openRequest;
        bool Active() => current() && request == _openRequest;
        var mounted = await MountChatAsync(client, selected.Id, Active,
            open: install => client.OpenSessionAsync(selected.Connected, token, install, 100));
        if (mounted == null || !Active()) return false;
        Select(mounted);
        await RefreshAsync();
        return true;
    }

    private async Task<ChatPick?> BrowseChatsAsync(string query, int limit, Func<bool> current, CancellationToken token)
    {
        var host = _host;
        var client = _gateway;
        var sheet = new Sheet("Resume a chat", null, 745, 708);
        var search = Ui.Input(query, client == null ? "Search titles, IDs or saved messages" : "Search gateway sessions");
        var status = Ui.Label("", "muted");
        var results = new StackPanel { Spacing = 6 };
        var find = new Button { Content = "Search", Classes = { "outline" } };
        var older = new Button { Content = "More chats", Classes = { "outline" }, IsVisible = false };
        var picks = new List<ChatPick>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        GatewaySessionCursor? cursor = null;
        bool loading = false;
        int offset = 0;
        string term = "";
        ChatPick? selected = null;
        _resumeList = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancel = lifetime.Token;
        sheet.Form.Children.Add(Ui.Columns(search, find, "*,Auto"));
        sheet.Form.Children.Add(status);
        sheet.Form.Children.Add(results);
        sheet.Form.Children.Add(older);
        find.Click += (_, _) => Run(() => LoadAsync(false));
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Run(() => LoadAsync(false));
        };
        search.TextChanged += (_, _) =>
        {
            bool valid = !loading && (search.Text ?? "").Trim() == term;
            older.IsEnabled = results.IsEnabled = valid;
        };
        older.Click += (_, _) => Run(() => LoadAsync(true));
        sheet.Opened += (_, _) => Run(() => LoadAsync(false));
        try { await sheet.OpenAsync(this, search, token); }
        finally { await lifetime.CancelAsync(); }
        return selected;

        async Task LoadAsync(bool append)
        {
            if (loading || cancel.IsCancellationRequested || !current()) return;
            loading = true;
            results.IsEnabled = older.IsEnabled = find.IsEnabled = false;
            sheet.Error.IsVisible = false;
            status.Text = "Finding conversations…";
            if (!append)
            {
                term = (search.Text ?? "").Trim();
                results.Children.Clear();
                picks.Clear();
                ids.Clear();
                _resumeList = null;
                older.IsVisible = false;
                offset = 0;
                cursor = null;
            }
            try
            {
                ChatPick[] rows;
                bool more;
                if (client == null)
                {
                    var choices = await Task.Run(() => host.Sessions.Browse(term, limit + 1, offset, cancel), cancel);
                    rows = choices.Take(limit).Select(item => new ChatPick(item, null)).ToArray();
                    more = choices.Count > limit;
                    offset += rows.Length;
                }
                else
                {
                    var page = await client.BrowseAsync(term, limit, cursor, cancel);
                    rows = page.Sessions.Select(item => new ChatPick(null, item)).ToArray();
                    cursor = page.NextCursor;
                    more = page.More;
                }
                if (!current() || cancel.IsCancellationRequested) return;
                foreach (var row in rows.Where(row => ids.Add(row.Id)))
                {
                    picks.Add(row);
                    int number = picks.Count;
                    var button = MakeResumeButton(row, number);
                    button.Click += (_, _) =>
                    {
                        if (!results.IsEnabled || !current() || cancel.IsCancellationRequested) return;
                        selected = row;
                        sheet.Close(true);
                    };
                    results.Children.Add(button);
                }
                _resumeList = picks.ToArray();
                older.IsVisible = more;
                status.Text = picks.Count == 0 ? "No matching conversations." :
                    $"{Ui.Quantity(picks.Count, "chat")}   ·   Select a chat to open it. No message will be sent.";
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (cancel.IsCancellationRequested) return;
                sheet.Fail(ex);
                status.Text = "Could not load the list. Search again to retry.";
            }
            finally
            {
                loading = false;
                find.IsEnabled = true;
                results.IsEnabled = older.IsEnabled = (search.Text ?? "").Trim() == term;
            }
        }
    }

    private static Button MakeResumeButton(ChatPick item, int number)
    {
        var title = Ui.Label($"{number}.  {item.Title}", "section");
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.MaxLines = 1;
        string model = string.IsNullOrWhiteSpace(item.Model) ? "" : "   ·   " + item.Model;
        var detail = Ui.Label(Ui.Quantity(item.Messages, "message") + model, "muted");
        var path = Ui.Label(string.IsNullOrEmpty(item.Workspace) ? item.Id : $"{item.Id}   ·   {item.Workspace}", "muted");
        detail.MaxLines = path.MaxLines = 1;
        detail.TextTrimming = path.TextTrimming = TextTrimming.CharacterEllipsis;
        var button = new Button
        {
            Classes = { "row" }, Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 4,
                Children = { Ui.Columns(title, Ui.Label(item.Time.ToLocalTime().ToString("g"), "muted"), "*,Auto"), detail, path }
            }
        };
        AutomationProperties.SetName(button, $"Open chat {number}, {item.Title}");
        ToolTip.SetTip(button, item.Workspace ?? item.Id);
        return button;
    }
}
