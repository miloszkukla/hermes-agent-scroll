using System.Text;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using SkiaSharp;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView
{
    private void PreviewFile(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatAttachment file }) Owner.Run(() => Owner.PreviewAttachmentAsync(file));
        if (sender is Button { DataContext: ChatItem item } && item.Source.Attachments is { Count: > 0 } files)
            Owner.Run(() => Owner.PreviewAttachmentsAsync(files));
    }
}

public sealed partial class MainWindow
{
    internal async Task PreviewAttachmentsAsync(IReadOnlyList<ChatAttachment> files)
    {
        if (files.Count == 1) { await PreviewAttachmentAsync(files[0]); return; }
        var names = files.Select((file, i) => $"{i + 1}  ·  {file.Name}").ToArray();
        if (await PickAsync(this, "Attachments", names) is { } choice)
            await PreviewAttachmentAsync(files[Array.IndexOf(names, choice)]);
    }

    private static Bitmap DecodePreview(byte[] bytes)
    {
        using var codec = SKCodec.Create(new MemoryStream(bytes, writable: false));
        if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Gif or
            SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp))
            throw new InvalidDataException("This image cannot be previewed.");
        var size = codec.Info;
        if (size.Width < 1 || size.Height < 1 || (long)size.Width * size.Height > 24_000_000 ||
            Math.Max(size.Width, size.Height) > 32768)
            throw new InvalidDataException("This image is too large to preview.");
        using var stream = new MemoryStream(bytes, writable: false);
        return new Bitmap(stream);
    }

    internal async Task PreviewAttachmentAsync(ChatAttachment file)
    {
        if (file.DataBase64.Length > (Attachments.MaxFileBytes + 2) / 3 * 4)
            throw new InvalidDataException("This attachment is too large to preview.");
        var bytes = Convert.FromBase64String(file.DataBase64);
        if (bytes.Length > Attachments.MaxFileBytes) throw new InvalidDataException("This attachment is too large to preview.");
        var sheet = new Sheet("Attachment", null, 790, 710);
        sheet.Form.Children.Add(Ui.Label(file.Name, "section"));
        sheet.Form.Children.Add(Ui.Label($"{file.MediaType}   ·   {bytes.Length:N0} bytes", "muted"));
        if (file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            using var image = await Task.Run(() => DecodePreview(bytes), _lifetime.Token);
            sheet.Form.Children.Add(new Image { Source = image, MaxHeight = 490, Stretch = Stretch.Uniform });
            sheet.Form.Children.Add(Ui.Label($"{image.PixelSize.Width} × {image.PixelSize.Height}", "signal"));
            await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
        }
        else if (file.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) && bytes.Length <= Attachments.MaxTextBytes)
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            sheet.Form.Children.Add(CodeText(text));
            sheet.Actions.Children.Insert(0, Ui.Button("Copy text", (s, _) => Run(() => Ui.CopyAsync((Button)s!, text))));
            await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
        }
        else throw new InvalidDataException("Choose a supported image or UTF-8 text file to preview.");
    }

    internal async Task PasteImageAsync()
    {
        RequireComposer();
        var chat = _current;
        if (chat.IsGroup) throw new InvalidOperationException("Group chats currently support text messages only.");
        var file = await ReadClipboardImageAsync();
        if (_current == chat) AttachToDraft(file);
    }

    private async Task<ChatAttachment> ReadClipboardImageAsync()
    {
        if (Clipboard == null) throw new InvalidOperationException("The clipboard is unavailable.");
        using var image = await Clipboard.TryGetBitmapAsync();
        if (image == null) throw new InvalidOperationException("Copy an image to the clipboard first.");
        if ((long)image.PixelSize.Width * image.PixelSize.Height > 24_000_000)
            throw new InvalidOperationException("Choose an image with at most 24 megapixels.");
        using var buffer = new MemoryStream();
        image.Save(buffer, PngBitmapEncoderOptions.Default);
        buffer.Position = 0;
        return await Attachments.ReadAsync("clipboard.png", buffer, _lifetime.Token);
    }

    private void RequireComposer()
    {
        if (_current.BrowsingInput)
            throw new InvalidOperationException("Return to your draft before attaching a file.");
        if (!_current.HasComposer)
            throw new InvalidOperationException("Open a writable chat or start a private branch first.");
    }

    private void AttachToDraft(ChatAttachment attachment)
    {
        RequireComposer();
        if (_current.Files.Count >= Attachments.Limit) throw new InvalidOperationException("Attach up to five files per turn.");
        _current.Files.Add(attachment);
        Chat.Composer.Focus();
    }
}
