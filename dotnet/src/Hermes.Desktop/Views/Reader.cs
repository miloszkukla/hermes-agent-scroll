using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Web;

namespace Hermes.Desktop.Views;

internal sealed record SavedSource(Uri Url, string Title, string Content, string Kind)
{
    internal static IReadOnlyList<SavedSource> Collect(IEnumerable<ChatMessage> messages)
    {
        var results = new List<SavedSource>();
        var seen = new HashSet<(string Address, string Text)>();
        static string Read(JsonElement element, string key) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var item) &&
            item.ValueKind == JsonValueKind.String ? item.GetString()! : "";

        void Add(JsonElement row, string field, string kind)
        {
            if (results.Count >= 64 || MarkdownView.LinkTarget(Read(row, "url")) is not { } link) return;
            var text = Read(row, field);
            if (string.IsNullOrWhiteSpace(text) || !seen.Add((link.AbsoluteUri, text))) return;
            var title = Read(row, "title").Trim();
            if (string.IsNullOrWhiteSpace(title)) title = link.IdnHost;
            results.Add(new(link, title[..Math.Min(500, title.Length)], text, kind));
        }

        foreach (var message in messages.Where(m => m.Role == "tool" && !m.IsError &&
                     (m.ToolName is "web_search" or "web_extract" || m.ToolName?.StartsWith("browser_", StringComparison.Ordinal) == true)).Take(64))
        {
            if (results.Count == 64) break;
            if (message.Content.Length > 120_000) continue;
            try
            {
                using var doc = JsonDocument.Parse(message.Content, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (message.ToolName == "web_search" && root.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Object && data.TryGetProperty("web", out var hits) && hits.ValueKind == JsonValueKind.Array)
                {
                    foreach (var hit in hits.EnumerateArray()) Add(hit, "description", "Search");
                }
                else if (message.ToolName == "web_extract" && root.TryGetProperty("results", out var pages) &&
                    pages.ValueKind == JsonValueKind.Array)
                {
                    foreach (var page in pages.EnumerateArray()) Add(page, "content", "Extract");
                }
                else if (message.ToolName?.StartsWith("browser_", StringComparison.Ordinal) == true)
                    Add(root, "snapshot", "Snapshot");
            }
            catch (JsonException) { } // An older or truncated tool receipt may have no complete page.
        }
        return results;
    }
}

public sealed partial class MainWindow
{
    private void Sources(object? sender, RoutedEventArgs e) => Run(SourcesAsync);

    internal Task SourcesAsync()
    {
        if (OpenInspector("Web sources") is not { } panel) return Task.CompletedTask;
        return ReadSourcesAsync(panel, null, _inspectorStop!.Token);
    }

    private async Task ReadSourcesAsync(StackPanel panel, long? before, CancellationToken token)
    {
        var chat = _current;
        var store = _host.Store;
        panel.Children.Clear();
        panel.Children.Add(Ui.Label("Reading saved results…", "muted"));
        var page = chat.Id is { } id && !chat.Remote && !chat.IsGroup
            ? await Task.Run(() => store.ReadSavedContent(id, SavedContent.Web, before, token), token)
            : new SavedContentPage(chat.DisplayedItems.Where(i => i.IsTool && !i.Preview).Reverse()
                .Select(i => i.Source).ToArray(), null, []);
        var sources = await Task.Run(() => SavedSource.Collect(page.Messages), token);
        if (token.IsCancellationRequested || chat != _current) return;
        ShowList();

        void ShowList()
        {
            panel.Children.Clear();
            ContentNavigation(panel, page, before == null, next => Run(() => ReadSourcesAsync(panel, next, token)));
            if (sources.Count == 0)
            {
                panel.Children.Add(Ui.Label("No readable web results on this page.", "section"));
                panel.Children.Add(Ui.Label("Results from approved searches, page extractions and browser snapshots will appear here.", "muted"));
                if (!_current.Remote)
                    panel.Children.Add(Ui.Button("Web settings", (_, _) => Run(() => SettingsAsync(connections: true)), "outline"));
                return;
            }
            panel.Children.Add(Ui.Label("Saved excerpts from this chat. No live pages are loaded.", "muted"));
            var query = Ui.Input(null, "Find a title, website or phrase");
            var list = new StackPanel { Spacing = 6 };
            panel.Children.Add(query);
            panel.Children.Add(list);
            void Filter()
            {
                list.Children.Clear();
                var filter = query.Text?.Trim() ?? "";
                foreach (var source in sources)
                {
                    if (filter.Length > 0 && !source.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                        !source.Url.IdnHost.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                        !source.Content.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                    var row = Ui.Button("", (_, _) => Read(source), "row");
                    var label = Ui.Label(source.Title, "section");
                    label.MaxLines = 2;
                    var excerpt = Ui.Label(source.Content[..Math.Min(180, source.Content.Length)].ReplaceLineEndings(" "), "muted");
                    excerpt.MaxLines = 3;
                    row.Content = new StackPanel
                    {
                        Spacing = 6, Children = { Ui.Label(source.Kind + " · " + source.Url.IdnHost, "signal"), label, excerpt }
                    };
                    list.Children.Add(row);
                }
                if (list.Children.Count == 0) list.Children.Add(Ui.Label("No matching sources.", "muted"));
            }
            query.TextChanged += (_, _) => Filter();
            Filter();
        }

        void Read(SavedSource source)
        {
            panel.Children.Clear();
            panel.Children.Add(Ui.Button("All sources", (_, _) => ShowList(), "outline"));
            panel.Children.Add(Ui.Label(source.Title, "section"));
            panel.Children.Add(Ui.Label(source.Url.AbsoluteUri, "muted"));
            panel.Children.Add(Ui.Row(
                Ui.Button("Review link", (_, _) => Run(() => OpenExternalAsync(source.Url)), "outline"),
                Ui.Button("Copy URL", (s, _) => Run(() => Ui.CopyAsync((Button)s!, source.Url.AbsoluteUri)), "flat")));
            panel.Children.Add(new SelectableTextBlock { Text = source.Content, TextWrapping = TextWrapping.Wrap, LineHeight = 22 });
        }
    }

    private static bool CanRead(string type) =>
        type.ToLowerInvariant() is "md" or "markdown" or "html" or "htm";

    private async Task ShowReadingViewAsync(StackPanel panel, string type, string text, Action back)
    {
        var token = _inspectorStop!.Token;
        var first = panel.Children.FirstOrDefault();
        bool html = type.ToLowerInvariant() is "html" or "htm";
        var value = html ? await Task.Run(() => PageText.PreviewHtmlAsync(text, token), token) : text;
        if (token.IsCancellationRequested || first != panel.Children.FirstOrDefault()) return;
        panel.Children.Clear();
        panel.Children.Add(Ui.Button("Back", (_, _) => back(), "outline"));
        panel.Children.Add(Ui.Label(html ? "HTML text · Scripts and embedded media are omitted." : "Markdown preview", "muted"));
        panel.Children.Add(new MarkdownView { Markdown = value });
    }

    private static string WithoutLineNumbers(string text)
    {
        using var input = new StringReader(text);
        var output = new StringBuilder();
        while (input.ReadLine() is { } line)
        {
            int separator = line.IndexOf('|');
            if (separator > 0 && int.TryParse(line.AsSpan(0, separator), out _)) line = line[(separator + 1)..];
            output.Append(line).Append('\n');
        }
        return output.ToString();
    }
}
