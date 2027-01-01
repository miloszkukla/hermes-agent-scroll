using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task SaveTranscriptAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat != _current || _closing || _checkingClose || chat.Submitting) return;
        if (chat.Remote || chat.ApiManaged || chat.Removed || chat.Id is not { } id)
        {
            chat.Warning = "Open a saved private conversation on this device to save its transcript.";
            return;
        }
        var host = _host;
        var workspace = chat.Workspace;
        var token = _lifetime.Token;
        bool Current() => !_closing && _current == chat && !chat.Removed && _host == host && _gateway == null &&
            chat.Id == id && chat.Workspace == workspace && (draft == null || chat.Draft == draft);
        chat.Warning = null;
        chat.Submitting = true;
        try
        {
            var command = SaveCommand.Parse(draft?.TrimStart()[5..]) ?? await ChooseTranscriptAsync(token);
            if (command == null || !Current()) return;
            if (command.Filename is { } file && !file.StartsWith('~') && !Path.IsPathRooted(file))
            {
                if (workspace == null || host.Settings.Ssh != null || host.Settings.Docker != null)
                    throw new ArgumentException("Choose a local project, use an absolute filename or omit the filename for a private save.");
                command = command with { Filename = Path.Combine(workspace, file) };
            }
            Task<bool> Review(SavePreview preview, CancellationToken ct) => OnDispatcherAsync(async () =>
            {
                if (!Current()) return false;
                var sheet = new Sheet("Review transcript", "Save file", 800, 700);
                sheet.Form.Children.Add(Ui.Label($"{preview.Format.ToUpperInvariant()}   ·   {preview.ByteCount:N0} bytes   ·   " +
                    Ui.Quantity(preview.MessageCount, "message") + (preview.Redacted ? "   ·   Extra redaction" : ""), "signal"));
                sheet.Form.Children.Add(CodeText(preview.Path));
                sheet.Form.Children.Add(Ui.Label(preview.Omissions, "muted"));
                sheet.Form.Children.Add(Ui.Label("Review for private information before sharing. Only the text below will be saved."));
                ShowReviewText(sheet, preview.Content, "Transcript preview");
                return await sheet.OpenAsync(this, sheet.Cancel, ct) && Current();
            }, ct);
            string? path = await Task.Run(() => host.SaveAsync(id, command, Review, token), token);
            if (path == null || !Current()) return;
            if (draft != null) chat.Draft = "";
            if (_inspector == "Saved transcript") HideInspector();
            if (OpenInspector("Saved transcript") is not { } panel) return;
            panel.Children.Add(Ui.Label("The reviewed transcript was saved on this device.", "section"));
            panel.Children.Add(CodeText(path));
            panel.Children.Add(Ui.Row(Ui.Button("Copy path", (sender, _) =>
                Run(() => Ui.CopyAsync((Button)sender!, path)), "outline")));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current()) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }
    }

    private async Task<SaveCommand?> ChooseTranscriptAsync(CancellationToken token)
    {
        var sheet = new Sheet("Save transcript", "Preview", 650, 540);
        string[] formats = ["md", "html", "json"];
        var format = new ComboBox { ItemsSource = new[] { "Markdown", "Offline HTML", "JSON transcript" }, SelectedIndex = 0 };
        sheet.Form.Children.Add(Ui.Field("Format", format, "For a full backup including attachments, choose Export JSON backup from the chat menu."));
        var name = Ui.Input(null, "Default location in this profile");
        var browse = Ui.Button("Browse…", (_, _) => Run(async () =>
        {
            var extension = formats[format.SelectedIndex];
            var output = await sheet.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Choose a new file", SuggestedFileName = $"hermes-{DateTime.Now:yyyyMMdd-HHmmss}.{extension}"
            });
            if (output == null) return;
            if (output.TryGetLocalPath() is not { } path)
                sheet.Fail(new ArgumentException("Choose a local file."));
            else name.Text = path;
        }), "outline");
        sheet.Form.Children.Add(Ui.Field("New file", Ui.Columns(name, browse, "*,Auto"),
            "Leave blank to save under sessions/saved. Relative names use the local project. Existing files are protected."));
        var redact = new CheckBox { Content = "Scan for additional credentials", IsChecked = true };
        sheet.Form.Children.Add(redact);
        sheet.Form.Children.Add(Ui.Label("The transcript includes saved messages. Drafts, media and private reasoning are omitted. Review the exact file before saving.", "muted"));
        if (!await sheet.OpenAsync(this, format, token)) return null;
        return new SaveCommand(formats[format.SelectedIndex], string.IsNullOrWhiteSpace(name.Text) ? null : name.Text.Trim(),
            redact.IsChecked == true);
    }

    private static void ShowReviewText(Sheet sheet, string content, string label, int lines = 12)
    {
        var text = Ui.Input(null, label, lines);
        text.IsReadOnly = true;
        text.FontFamily = Ui.Font("MonoFont");
        var offsets = new List<int> { 0 };
        while (offsets[^1] + 8192 < content.Length)
        {
            int end = offsets[^1] + 8192;
            if (char.IsHighSurrogate(content[end - 1]) || content[end - 1] == '\r' && content[end] == '\n') end--;
            offsets.Add(end);
        }
        int page = 0;
        var position = Ui.Label("", "muted");
        var previous = new Button { Content = "Previous", Classes = { "compact" } };
        var next = new Button { Content = "Next", Classes = { "compact" } };
        previous.Click += (_, _) => Show(page - 1);
        next.Click += (_, _) => Show(page + 1);
        if (offsets.Count > 1) sheet.Form.Children.Add(Ui.Row(previous, position, next));
        sheet.Form.Children.Add(text);
        void Show(int index)
        {
            page = index;
            text.Text = content[offsets[page]..(page + 1 < offsets.Count ? offsets[page + 1] : content.Length)];
            text.CaretIndex = 0;
            position.Text = $"Page {page + 1} of {offsets.Count}";
            previous.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < offsets.Count;
        }
        Show(0);
    }
}
