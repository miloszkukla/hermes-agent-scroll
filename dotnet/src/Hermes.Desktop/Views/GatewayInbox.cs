using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Gateway;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void GatewayUnread(bool unread)
    {
        InboxUnread.IsVisible = unread;
        ToolTip.SetTip(InboxButton, unread ? "Gateway inbox  ·  Unread results" : "Gateway inbox");
    }

    private async Task GatewayInboxAsync(GatewayClient client)
    {
        var sheet = new Sheet("Gateway inbox", null, 805, 730);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        var filter = Ui.Input(null, "Search recent results and job names");
        filter.MaxLength = 256;
        var unread = new CheckBox { Content = "Unread only" };
        var summary = Ui.Label("LOADING RESULTS…", "signal");
        var results = new StackPanel { Spacing = 18 };
        const int pageSize = 12;
        int offset = 0, limit = 50;
        var previous = new Button { Content = "Previous", Classes = { "flat" } };
        var next = new Button { Content = "Next", Classes = { "flat" } };
        var refresh = new Button { Content = "Refresh", Classes = { "outline" } };
        var load = new Button { Content = "Load more", Classes = { "flat" } };
        previous.IsVisible = next.IsVisible = load.IsVisible = false;
        sheet.Form.Children.Add(Ui.Label($"Scheduled results from {client.ProfileId} on the connected gateway. Read status is shared with its other clients.", "muted"));
        sheet.Form.Children.Add(Ui.Columns(filter, unread, "*,Auto"));
        sheet.Form.Children.Add(Ui.Columns(summary, Ui.Row(previous, next), "*,Auto"));
        sheet.Form.Children.Add(results);
        sheet.Actions.Children.Insert(0, load);
        sheet.Actions.Children.Insert(1, refresh);
        GatewayInboxItem? open = null;
        GatewayInbox? page = null;
        bool loading = false;

        void Draw()
        {
            if (page == null) return;
            string term = filter.Text?.Trim() ?? "";
            var visible = page.Items.Where(row => (unread.IsChecked != true || row.Unread) &&
                (row.JobName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                 row.Preview.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
            offset = Math.Clamp(offset, 0, Math.Max(0, (visible.Length - 1) / pageSize * pageSize));
            summary.Text = $"{page.UnreadCount:N0} UNREAD" + (visible.Length == 0 ? "" :
                $"    ·    {offset + 1}–{Math.Min(offset + pageSize, visible.Length)} OF {visible.Length}");
            previous.IsVisible = next.IsVisible = visible.Length > pageSize;
            previous.IsEnabled = offset > 0;
            next.IsEnabled = offset + pageSize < visible.Length;
            load.IsVisible = page.Items.Count == limit && limit < 200;
            results.Children.Clear();
            if (visible.Length == 0)
                results.Children.Add(Ui.Label(page.Items.Count == 0 ? "No results yet." : "No matching results in this selection.", "muted"));
            foreach (var item in visible.Skip(offset).Take(pageSize))
            {
                var info = new StackPanel { Spacing = 6 };
                info.Children.Add(Ui.Label((item.Unread ? "UNREAD   ·   " : "") + (item.Running ? "RUNNING   ·   " : "") +
                    $"{item.DeliveredAt.ToLocalTime():g}", "signal"));
                info.Children.Add(Ui.Label(string.IsNullOrWhiteSpace(item.JobName) ? "Scheduled result" : item.JobName, "section"));
                var preview = Ui.Label(item.Preview.Length == 0 ? "Open the chat to see the result." :
                    item.Preview[..Math.Min(item.Preview.Length, 512)].Trim(), "muted");
                preview.MaxLines = 2;
                preview.TextTrimming = TextTrimming.CharacterEllipsis;
                info.Children.Add(preview);
                var view = Ui.Button("Open chat", (_, _) => { open = item; sheet.Close(true); }, item.Unread ? "outline" : "flat");
                var toggle = Ui.Button(item.Unread ? "Mark read" : "Mark unread", async (_, _) => await LoadAsync(item), "flat");
                results.Children.Add(Ui.Columns(info, new StackPanel { Spacing = 4, Children = { view, toggle } }, "*,Auto"));
            }
        }

        async Task LoadAsync(GatewayInboxItem? toggle = null, bool extend = false)
        {
            if (loading || _gateway != client || token.IsCancellationRequested) return;
            loading = true;
            refresh.IsEnabled = load.IsEnabled = results.IsEnabled = false;
            sheet.Error.IsVisible = false;
            try
            {
                if (toggle != null) await client.SetInboxReadAsync(toggle.SessionId, toggle.Unread, token);
                int requested = extend ? Math.Min(200, limit + 50) : limit;
                var loaded = await client.ListInboxAsync(requested, token);
                if (token.IsCancellationRequested || _gateway != client) return;
                limit = requested;
                page = loaded;
                GatewayUnread(page.UnreadCount != 0);
                Draw();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (GatewayRpcException ex) when (ex.Code == -32601 || ex.Message is "inbox_unavailable" or "method_not_found")
            {
                summary.Text = "INBOX UNAVAILABLE";
                results.Children.Clear();
                results.Children.Add(Ui.Label("This gateway does not provide a routine inbox for this connection.", "muted"));
                load.IsVisible = previous.IsVisible = next.IsVisible = false;
                page = null;
            }
            catch (Exception ex)
            {
                if (page == null) summary.Text = "COULD NOT LOAD RESULTS";
                sheet.Fail(ex);
            }
            finally
            {
                loading = false;
                refresh.IsEnabled = load.IsEnabled = results.IsEnabled = true;
            }
        }

        previous.Click += (_, _) => { offset -= pageSize; Draw(); };
        next.Click += (_, _) => { offset += pageSize; Draw(); };
        refresh.Click += async (_, _) => await LoadAsync();
        load.Click += async (_, _) => await LoadAsync(extend: true);
        filter.TextChanged += (_, _) => { offset = 0; Draw(); };
        unread.IsCheckedChanged += (_, _) => { offset = 0; Draw(); };
        sheet.Opened += async (_, _) => await LoadAsync();
        try { await sheet.OpenAsync(this, filter, token); }
        finally { lifetime.Cancel(); }
        if (_gateway != client || _closing || !client.IsConnected) return;
        if (open != null)
        {
            await OpenAsync(open.SessionId);
            if (_gateway != client || _current.Id != open.SessionId || _closing) return;
            if (open.Unread) await client.SetInboxReadAsync(open.SessionId, cancellationToken: _lifetime.Token);
        }
        await RefreshAsync();
    }
}
