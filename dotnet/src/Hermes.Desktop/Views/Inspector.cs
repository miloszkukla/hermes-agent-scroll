using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;
using Markdig;
using Markdig.Syntax;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _inspectorStop;
    private WorkspaceTools? _inspectorTools;
    private Bitmap? _filePreview;
    private string? _previewPath;

    private void HideInspector()
    {
        _inspector = null;
        _queueReview = null;
        _sideQuestion = null;
        _remoteActivity = null;
        _remoteCards = null;
        _previewPath = null;
        _inspectorStop?.Cancel();
        _inspectorStop?.Dispose();
        _inspectorStop = null;
        _inspectorTools?.Dispose();
        _inspectorTools = null;
        Inspector.Child = null;
        _filePreview?.Dispose();
        _filePreview = null;
        Inspector.IsVisible = false;
        FitPanels();
    }

    private StackPanel? OpenInspector(string title)
    {
        var same = _inspector == title;
        HideInspector();
        if (same) return null;
        CollapseSplit();
        _inspector = title;
        _inspectorStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var content = new StackPanel { Spacing = 12 };
        var grid = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 18 };
        var heading = Ui.Label(title, "display");
        heading.FontSize = 23;
        grid.Children.Add(Ui.Columns(heading, Ui.Button("Close", (_, _) => HideInspector(), "compact"), "*,Auto"));
        var scroll = new ScrollViewer { Content = content };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        Inspector.Child = grid;
        Inspector.IsVisible = true;
        FitPanels();
        return content;
    }

    private void Find(object? sender, RoutedEventArgs e)
        => FindInChat();

    internal void FindInChat()
    {
        var panel = OpenInspector("Find in chat");
        if (panel == null) return;
        var host = _host;
        var chat = _current;
        var lifetime = _inspectorStop!.Token;
        CancellationTokenSource? active = null;
        var query = Ui.Input(null, "Find text");
        query.Name = "FindQuery";
        query.MaxLength = 256;
        var matches = new StackPanel { Spacing = 4 };
        panel.Children.Add(query);
        if (chat.Remote) panel.Children.Add(Ui.Label("Searching loaded gateway messages. Load earlier pages to include them.", "muted"));
        panel.Children.Add(matches);
        query.TextChanged += (_, _) =>
        {
            active?.Cancel();
            matches.Children.Clear();
            if (lifetime.IsCancellationRequested || string.IsNullOrWhiteSpace(query.Text)) return;
            var text = query.Text;
            var search = active = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Run(() => SearchAsync(text, search));
        };
        query.Focus();

        async Task SearchAsync(string text, CancellationTokenSource search)
        {
            var token = search.Token;
            try
            {
                bool stored = !chat.Remote && !chat.IsGroup && chat.Id != null && !chat.Removed;
                foreach (var item in chat.DisplayedItems.Reverse().Where(i => !stored || i.Source.Sequence == 0))
                {
                    if (matches.Children.Count == 100) break;
                    var index = item.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase);
                    if (index < 0) continue;
                    var from = Math.Max(0, index - 45);
                    var label = Ui.Label(item.Text.Substring(from, Math.Min(item.Text.Length - from, 140)));
                    var button = Ui.Button("", (_, _) => Chat.ShowHistoryItem(item), "row");
                    button.Content = label;
                    matches.Children.Add(button);
                }
                if (stored && matches.Children.Count < 100)
                {
                    int remaining = 100 - matches.Children.Count;
                    await Task.Delay(150, token);
                    var rows = await Task.Run(() => host.Store.FindMessages(chat.Id!, text, remaining, token), token);
                    if (token.IsCancellationRequested || chat != _current || host != _host) return;
                    foreach (var hit in rows)
                    {
                        var button = Ui.Button("", (_, _) => Run(() => LocateMessageAsync(chat, hit.Sequence)), "row");
                        button.Content = Ui.Label(hit.Snippet);
                        matches.Children.Add(button);
                    }
                }
                if (matches.Children.Count == 0) matches.Children.Add(Ui.Label("No matches", "muted"));
            }
            finally
            {
                if (active == search) active = null;
                search.Dispose();
            }
        }
    }

    private async Task<(WorkspaceTools, StackPanel)?> OpenProjectInspectorAsync(string title)
    {
        if (_current.Remote) throw new InvalidOperationException("This panel works with local projects. Ask the connected agent to inspect its workspace.");
        if (_current.Workspace == null && !await PickProjectAsync()) return null;
        if (OpenInspector(title) is not { } panel) return null;
        var chat = _current;
        _inspectorTools = new WorkspaceTools(_host.Profile.Home, chat.Workspace, (r, t) => ApproveAsync(chat, r, t),
            supportsVision: true, docker: _host.Settings.Docker, ssh: _host.Settings.Ssh);
        return (_inspectorTools, panel);
    }

    private void Files(object? sender, RoutedEventArgs e) => Run(ProjectFilesAsync);

    internal Task ProjectFilesAsync() => ProjectFilesAsync(".");

    private async Task ProjectFilesAsync(string initialPath)
    {
        if (await OpenProjectInspectorAsync("Project files") is not { } state) return;
        var (tools, panel) = state;
        var token = _inspectorStop!.Token;
        int sequence = 0;
        async Task Visit(string path, int offset = 1)
        {
            var current = ++sequence;
            bool picture = Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif";
            var reply = await tools.ExecuteAsync(picture
                ? new("preview", "vision_analyze", JsonSerializer.Serialize(new { image_url = path, question = "Local preview" }))
                : new("preview", "read_file", JsonSerializer.Serialize(new { path, offset })), token);
            if (sequence != current || token.IsCancellationRequested) return;
            using var document = JsonDocument.Parse(reply.Content);
            var result = document.RootElement;
            panel.Children.Clear();
            _filePreview?.Dispose();
            _filePreview = null;
            var back = Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : ".";
            if (path != ".") panel.Children.Add(Ui.Button("Up one level", (_, _) => Run(() => Visit(back)), "outline"));
            panel.Children.Add(Ui.Label(path == "." ? _current.Workspace ?? "" : path, "muted"));
            _previewPath = null;
            if (reply.IsError)
            {
                panel.Children.Add(Ui.Label(result.TryGetProperty("error", out var error) ? error.ToString() : reply.Content, "error"));
                return;
            }
            if (reply.Attachments is [var file])
            {
                var bitmap = await Task.Run(() => DecodePreview(Convert.FromBase64String(file.DataBase64)), token);
                if (sequence != current || token.IsCancellationRequested) { bitmap.Dispose(); return; }
                _filePreview = bitmap;
                _previewPath = path;
                panel.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 440 });
                panel.Children.Add(Ui.Label($"{result.GetProperty("original_width")} × {result.GetProperty("original_height")}", "signal"));
                panel.Children.Add(Ui.Row(
                    Ui.Button("Preview", (_, _) => Run(() => PreviewAttachmentAsync(file)), "outline"),
                    Ui.Button("Attach", (_, _) => Run(() => { AttachToDraft(file); return Task.CompletedTask; }))));
                panel.Children.Add(Ui.Label("Images are resized for the model. Attaching adds the preview to the draft.", "muted"));
            }
            else if (result.TryGetProperty("entries", out var entries))
            {
                foreach (var item in entries.EnumerateArray().OrderBy(i => i.GetProperty("type").GetString()).ThenBy(i => i.GetProperty("name").GetString()))
                {
                    var name = item.GetProperty("name").GetString()!;
                    var next = path == "." ? name : Path.Combine(path, name);
                    var directory = item.GetProperty("type").GetString() == "directory";
                    var button = Ui.Button("", (_, _) => Run(() => Visit(next)), "row");
                    button.Content = Ui.Label(directory ? name + "/" : name, directory ? "section" : null);
                    panel.Children.Add(button);
                }
                if (entries.GetArrayLength() == 0) panel.Children.Add(Ui.Label("No visible files.", "muted"));
            }
            else
            {
                string text = result.GetProperty("content").GetString() ?? "";
                var excerpt = WithoutLineNumbers(text);
                _previewPath = path;
                var type = Path.GetExtension(path).TrimStart('.');
                if (_current is { Id: { } id, Busy: false } && _host.FileHistory(id, path).Count > 0)
                    panel.Children.Add(Ui.Button("File history", (_, _) => Run(() => FileHistoryAsync(path)), "outline"));
                if (CanRead(type))
                    panel.Children.Add(Ui.Button("Reading view", (_, _) => Run(() =>
                        ShowReadingViewAsync(panel, type, excerpt, () => Run(() => Visit(path, offset)))), "outline"));
                panel.Children.Add(Ui.Row(
                    Ui.Button("Copy preview", (s, _) => Run(() => Ui.CopyAsync((Button)s!, excerpt))),
                    Ui.Button("Attach excerpt", (_, _) => Run(() =>
                    {
                        var bytes = Encoding.UTF8.GetBytes(excerpt);
                        if (bytes.Length > Attachments.MaxTextBytes || bytes.Contains((byte)0))
                            throw new InvalidDataException("Choose a text excerpt of up to 256 KiB.");
                        AttachToDraft(new(Path.GetFileNameWithoutExtension(path) + ".excerpt.md", "text/plain", Convert.ToBase64String(bytes)));
                        return Task.CompletedTask;
                    }))));
                panel.Children.Add(CodeText(text));
                if (result.TryGetProperty("next_offset", out var next) && next.ValueKind == JsonValueKind.Number)
                {
                    var number = next.GetInt32();
                    panel.Children.Add(Ui.Button("Next lines", (_, _) => Run(() => Visit(path, number))));
                }
            }
        }
        await Visit(initialPath);
    }

    private static SelectableTextBlock CodeText(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.Font("MonoFont"), FontSize = 13, LineHeight = 20
    };

    private void Terminal(object? sender, RoutedEventArgs e) => Run(ShellAsync);
    private void Changes(object? sender, RoutedEventArgs e) => Run(() => ShowChangesAsync());

    private async Task ShellAsync()
    {
        if (await OpenProjectInspectorAsync("Run a command") is not { } state) return;
        var (tools, panel) = state;
        var token = _inspectorStop!.Token;
        panel.Children.Add(Ui.Label(_current.Workspace ?? "", "muted"));
        if (_host.Settings.Docker is { } container)
            panel.Children.Add(Ui.Label($"Docker   ·   {container.Image}", "signal"));
        if (_host.Settings.Ssh is { } ssh)
            panel.Children.Add(Ui.Label($"SSH   ·   {ssh.User}@{ssh.Host}   ·   {ssh.RemoteDirectory}", "signal"));
        var input = Ui.Input(null, "Shell command", 3);
        panel.Children.Add(input);
        var output = CodeText("");
        var start = Ui.Button("Review and run", (_, _) => { }, "outline");
        CancellationTokenSource? commandStop = null;
        var stop = Ui.Button("Stop", (_, _) => commandStop?.Cancel());
        stop.IsVisible = false;
        panel.Children.Add(Ui.Row(start, stop));
        panel.Children.Add(output);
        async Task Execute()
        {
            var command = input.Text?.Trim() ?? "";
            if (command.Length == 0 || commandStop != null || token.IsCancellationRequested) return;
            commandStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            start.IsEnabled = false;
            stop.IsVisible = true;
            try
            {
                var reply = await tools.ExecuteAsync(new ToolCall("command", "terminal", JsonSerializer.Serialize(new { command })), commandStop.Token);
                using var document = JsonDocument.Parse(reply.Content);
                var result = document.RootElement;
                var error = result.TryGetProperty("error", out var message) ? message.GetString() : null;
                if (result.TryGetProperty("output", out var text))
                    output.Text = text.GetString() + (error != null ? "\n\n" + error : "") +
                        (result.TryGetProperty("exit_code", out var exit) ? $"\n\nExit {exit}" : "");
                else output.Text = error ?? reply.Content;
            }
            catch (OperationCanceledException)
            {
                output.Text = _host.Settings.Ssh == null ? "Stopped." : "SSH disconnected. The remote command may still be running.";
            }
            finally
            {
                commandStop.Dispose();
                commandStop = null;
                stop.IsVisible = false;
                start.IsEnabled = !token.IsCancellationRequested;
            }
        }
        start.Click += (_, _) => Run(Execute);
        input.Focus();
    }

    private void Artifacts(object? sender, RoutedEventArgs e) => Run(ArtifactsAsync);

    internal Task ArtifactsAsync()
    {
        if (OpenInspector("Artifacts") is not { } panel) return Task.CompletedTask;
        return ReadArtifactsAsync(panel, null, _inspectorStop!.Token);
    }

    private async Task ReadArtifactsAsync(StackPanel panel, long? before, CancellationToken token)
    {
        var chat = _current;
        var store = _host.Store;
        panel.Children.Clear();
        panel.Children.Add(Ui.Label("Reading saved responses…", "muted"));
        var page = chat.Id is { } id && !chat.Remote && !chat.IsGroup
            ? await Task.Run(() => store.ReadSavedContent(id, SavedContent.Code, before, token), token)
            : new SavedContentPage(chat.DisplayedItems.Where(i => i.IsAssistant && !i.IsStreaming && !i.Preview)
                .Reverse().Select(i => i.Source).ToArray(), null, []);
        if (token.IsCancellationRequested || chat != _current) return;
        PopulateArtifacts(panel, page, before, token);
    }

    private void ContentNavigation(StackPanel panel, SavedContentPage page, bool first, Action<long?> open)
    {
        var chat = _current;
        if (!first) panel.Children.Add(Ui.Button("Most recent", (_, _) => open(null), "compact"));
        if (page.Before != null) panel.Children.Add(Ui.Button("Earlier results", (_, _) => open(page.Before), "outline"));
        foreach (var sequence in page.Oversized)
            panel.Children.Add(Ui.Button("Large result · Show in chat", (_, _) => Run(() => LocateMessageAsync(chat, sequence)), "outline"));
        if (chat.Remote) panel.Children.Add(Ui.Label("From loaded gateway messages. Load earlier pages to see more.", "muted"));
    }

    private void PopulateArtifacts(StackPanel panel, SavedContentPage page, long? before, CancellationToken token)
    {
        panel.Children.Clear();
        if (!_current.Remote)
            panel.Children.Add(Ui.Button("Generated images", (_, _) => Run(() => GalleryAsync()), "outline"));
        ContentNavigation(panel, page, before == null, next => Run(() => ReadArtifactsAsync(panel, next, token)));
        int headerCount = panel.Children.Count;
        foreach (var item in page.Messages)
        {
            foreach (var code in Markdown.Parse(item.Content).Descendants<FencedCodeBlock>())
            {
                string value = code.Lines.ToString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                var type = string.IsNullOrWhiteSpace(code.Info) ? "Code" : code.Info;
                var label = $"{type}  ·  {code.Lines.Count} lines";
                var preview = Ui.Label(value[..Math.Min(value.Length, 120)], "muted");
                preview.MaxLines = 3;
                panel.Children.Add(Ui.Label(label, "section"));
                panel.Children.Add(preview);
                if (CanRead(type))
                    panel.Children.Add(Ui.Button("Reading view", (_, _) => Run(() =>
                        ShowReadingViewAsync(panel, type, value, () => PopulateArtifacts(panel, page, before, token))), "outline"));
                panel.Children.Add(Ui.Row(
                    Ui.Button("Open", (_, _) => Run(() => ShowTextAsync(label, value))),
                    Ui.Button("Copy", async (s, _) => await Ui.CopyAsync((Button)s!, value)),
                    Ui.Button("Save", (_, _) => Run(() => SaveArtifactAsync(type, value)))));
            }
        }
        if (panel.Children.Count == headerCount)
            panel.Children.Add(Ui.Label("Code blocks from Hermes responses appear here. Open a conversation to browse its artifacts.", "muted"));
    }

    private async Task SaveArtifactAsync(string type, string value)
    {
        string extension = type.ToLowerInvariant() switch
        {
            "cs" or "csharp" => "cs", "typescript" or "ts" => "ts", "javascript" or "js" => "js",
            "py" or "python" => "py", "json" => "json", "html" => "html", "css" => "css", "sql" => "sql",
            "xml" => "xml", "yaml" => "yaml", _ => "md"
        };
        var file = await StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = "artifact." + extension });
        if (file == null) return;
        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(value));
    }
}
