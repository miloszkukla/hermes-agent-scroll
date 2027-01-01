using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private void Recall(object? sender, RoutedEventArgs e) => Run(() => RecallAsync(Query.Text));

    internal async Task RecallAsync(string? initial = null)
    {
        if (_gateway != null) { await GatewayCommandAsync(("/search " + initial).TrimEnd()); return; }
        var host = _host;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var sheet = new Sheet("Recall earlier chats", null, 730, 710);
        var query = Ui.Input(initial, "Search words, quoted phrases or a session link");
        var period = new ComboBox { ItemsSource = new[] { "Any time", "Past day", "Past week", "Past month" }, SelectedIndex = 0 };
        var role = new ComboBox { ItemsSource = new[] { "Messages", "You", "Hermes", "Tool results" }, SelectedIndex = 0 };
        var submit = new Button { Content = "Search", Classes = { "primary" } };
        var status = Ui.Label("", "muted");
        var list = new StackPanel { Spacing = 12 };
        sheet.Form.Children.Add(Ui.Label("Search this agent’s local history. Branches are grouped by their original chat. Archived chats are hidden.", "muted"));
        sheet.Form.Children.Add(Ui.Columns(query, submit, "*,Auto"));
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("When the chat started", period), Ui.Field("Speaker", role)));
        sheet.Form.Children.Add(status);
        sheet.Form.Children.Add(list);
        string? selected = null;
        long? anchor = null;
        bool beside = false;
        int generation = 0;
        void Choose(string id, long? message, bool split)
        {
            selected = id;
            anchor = message;
            beside = split;
            sheet.Close(true);
        }

        void Add(string id, string title, string? when, string preview, string link, long? message)
        {
            var name = Ui.Label(title, "section");
            name.MaxLines = 2;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var text = Ui.Label(preview);
            text.MaxLines = 4;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            var date = DateTimeOffset.TryParse(when, out var time) ? time.ToLocalTime().ToString("g") : "";
            var buttons = Ui.Row(Ui.Button("Open chat", (_, _) => Choose(id, message, false), "outline"),
                Ui.Button("Copy link", async (_, _) => await Ui.CopyAsync(sheet, link + (message == null ? "" : $" #{message}")), "flat"));
            if (Bounds.Width >= SplitMinimum && id != _current.Id)
                buttons.Children.Add(Ui.Button("Open beside", (_, _) => Choose(id, message, true), "flat"));
            list.Children.Add(new StackPanel
            {
                Spacing = 8, Children = { Ui.Columns(name, Ui.Label(date, "muted"), "*,Auto"), text, buttons, new Separator() }
            });
        }

        async Task SearchAsync()
        {
            int request = ++generation;
            sheet.Error.IsVisible = false;
            list.Children.Clear();
            status.Text = "Searching…";
            try
            {
                var value = query.Text?.Trim() ?? "";
                string? session = null;
                long? message = null;
                if (value.StartsWith("@session:", StringComparison.Ordinal))
                {
                    var fields = value.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                    session = fields[0];
                    value = fields.Length > 1 ? fields[1].Trim() : "";
                    if (value.StartsWith('#') && long.TryParse(value[1..], out var number))
                    {
                        message = number;
                        value = "";
                    }
                }
                var args = JsonSerializer.SerializeToElement(new
                {
                    query = value, session_id = session, around_message_id = message, sort = "newest", limit = 10,
                    role_filter = role.SelectedIndex switch { 1 => "user", 2 => "assistant", 3 => "tool", _ => "user,assistant" },
                    after = period.SelectedIndex switch { 1 => "24h", 2 => "7d", 3 => "30d", _ => (string?)null }
                });
                var result = await Task.Run(() => host.Recall(args, stop.Token), stop.Token);
                if (request != generation || stop.IsCancellationRequested || !sheet.IsVisible) return;
                using var document = JsonDocument.Parse(result.Content);
                var root = document.RootElement;
                if (result.IsError) throw new ArgumentException(root.GetProperty("error").GetString());
                static string Text(JsonElement item, string field) =>
                    item.TryGetProperty(field, out var element) ? element.GetString() ?? "" : "";
                if (root.TryGetProperty("results", out var matches))
                {
                    status.Text = root.TryGetProperty("message", out var note) && note.GetString() is { } messageText
                        ? messageText : matches.GetArrayLength() switch
                        {
                            0 => "No matching conversations.", 1 => "1 conversation", var count => $"{count} conversations"
                        };
                    foreach (var item in matches.EnumerateArray())
                    {
                        bool hit = item.TryGetProperty("match_message_id", out var match);
                        Add(Text(item, "session_id"), Text(item, "title"), Text(item, hit ? "when" : "started_at"),
                            Text(item, hit ? "snippet" : "preview"), Text(item, "link"), hit ? match.GetInt64() : null);
                    }
                }
                else
                {
                    var meta = root.GetProperty("session_meta");
                    var rows = root.GetProperty("messages").EnumerateArray().ToArray();
                    var nearby = rows.FirstOrDefault(row => row.TryGetProperty("anchor", out var flag) && flag.GetBoolean());
                    string excerpt = nearby.ValueKind == JsonValueKind.Undefined ? Text(root, "summary") : Text(nearby, "content");
                    Add(Text(root, "session_id"), Text(meta, "title"), Text(meta, "started_at"), excerpt, Text(root, "link"), message);
                    status.Text = "Session link";
                }
            }
            catch (Exception ex) when (request == generation && !stop.IsCancellationRequested)
            {
                status.Text = "";
                sheet.Fail(ex);
            }
            catch (Exception) when (request != generation || stop.IsCancellationRequested) { }
        }

        submit.Click += (_, _) => Run(SearchAsync);
        query.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Run(SearchAsync);
        };
        sheet.Opened += (_, _) => Run(SearchAsync);
        await sheet.OpenAsync(this, query, stop.Token);
        await stop.CancelAsync();
        if (selected == null || _host != host || _gateway != null) return;
        if (beside) await SplitAsync(selected);
        else await OpenAsync(selected);
        if (_current.Id == selected && anchor != null && _current.Items.FirstOrDefault(it => it.Source.Sequence == anchor) is ChatItem row)
            Chat.FindItem(row);
    }
}
