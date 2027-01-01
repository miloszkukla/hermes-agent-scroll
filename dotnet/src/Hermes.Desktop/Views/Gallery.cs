using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class ChatView
{
    private void OpenImage(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatItem { HasGeneratedImage: true } item }) return;
        Owner.Run(async () =>
        {
            using var json = JsonDocument.Parse(item.Source.Content);
            if (json.RootElement.TryGetProperty("image", out var image) && image.GetString() is { } id)
                await Owner.GalleryAsync(id);
        });
    }
}

public sealed partial class MainWindow
{
    internal async Task GalleryAsync(string? selected = null)
    {
        var host = _host;
        var chat = _current;
        if (chat.Remote) throw new InvalidOperationException("Switch to this device to view generated images.");
        var ids = (await Task.Run(() => host.Images.List(512), _lifetime.Token)).ToList();
        if (host != _host || chat != _current || _closing) return;
        int index = selected == null ? 0 : ids.IndexOf(selected);
        if (index < 0) throw new InvalidOperationException("This image is no longer in the local gallery.");

        var sheet = new Sheet("Generated images", null, 780, 740);
        var title = Ui.Label("", "section");
        var details = Ui.Label("", "muted");
        var preview = new Image { MaxHeight = 430, Stretch = Stretch.Uniform };
        var newer = new Button { Content = "Newer", Classes = { "outline" } };
        var older = new Button { Content = "Older", Classes = { "outline" } };
        var remove = new Button { Content = "Delete…", Classes = { "flat" } };
        var attach = new Button { Content = "Attach to draft", Classes = { "outline" } };
        var save = new Button { Content = "Save as…", Classes = { "primary" } };
        var actions = Ui.Row(attach, save, remove);
        var setup = Ui.Button("Image settings", (_, _) => sheet.Close(true), "outline");
        sheet.Form.Children.Add(Ui.Columns(title, Ui.Row(newer, older), "*,Auto"));
        sheet.Form.Children.Add(preview);
        sheet.Form.Children.Add(details);
        sheet.Form.Children.Add(actions);
        sheet.Actions.Children.Insert(0, setup);
        Bitmap? bitmap = null;
        ChatAttachment? file = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = lifetime.Token;
        sheet.Closed += (_, _) => lifetime.Cancel();
        bool loading = false;
        newer.Click += (_, _) => Run(() => LoadAsync(index - 1));
        older.Click += (_, _) => Run(() => LoadAsync(index + 1));
        remove.Click += (_, _) => Run(DeleteAsync);
        attach.Click += (_, _) => AddToDraft();
        save.Click += (_, _) => Run(ExportAsync);

        async Task LoadAsync(int next)
        {
            if (loading || token.IsCancellationRequested) return;
            loading = true;
            actions.IsVisible = newer.IsEnabled = older.IsEnabled = false;
            sheet.Error.IsVisible = false;
            file = null;
            preview.Source = null;
            bitmap?.Dispose();
            bitmap = null;
            try
            {
                if (ids.Count == 0)
                {
                    title.Text = "No generated images yet";
                    details.Text = "Set up an image model in Settings and ask the agent to create an image. You can review each request before it runs.";
                    newer.IsVisible = older.IsVisible = false;
                    return;
                }
                index = Math.Clamp(next, 0, ids.Count - 1);
                var id = ids[index];
                title.Text = $"Image {index + 1} of {ids.Count}";
                details.Text = "Opening local image…";
                var loaded = await Task.Run(() =>
                {
                    var item = host.Images.Read(id);
                    return (item, image: DecodePreview(Convert.FromBase64String(item.DataBase64)));
                }, token);
                if (token.IsCancellationRequested)
                {
                    loaded.image.Dispose();
                    return;
                }
                file = loaded.item;
                preview.Source = bitmap = loaded.image;
                details.Text = $"{bitmap.PixelSize.Width} × {bitmap.PixelSize.Height}   ·   PNG   ·   {file.Name}";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                details.Text = "The saved file could not be opened.";
                sheet.Fail(ex);
            }
            finally
            {
                loading = false;
                newer.IsEnabled = index > 0;
                older.IsEnabled = index + 1 < ids.Count;
                actions.IsVisible = ids.Count > 0;
                save.IsEnabled = file != null;
                attach.IsEnabled = file != null && chat.HasComposer && chat.Files.Count < Attachments.Limit &&
                    file.DataBase64.Length <= (Attachments.MaxFileBytes + 2) / 3 * 4;
                ToolTip.SetTip(attach, attach.IsEnabled ? "Add to the composer without sending" :
                    "Choose a writable chat with room for an image up to 5 MiB.");
            }
        }

        void AddToDraft()
        {
            if (chat != _current || host != _host || file == null || !chat.HasComposer ||
                chat.Files.Count >= Attachments.Limit || Convert.FromBase64String(file.DataBase64).Length > Attachments.MaxFileBytes)
                return;
            chat.Files.Add(file);
            sheet.Close(false);
        }

        async Task ExportAsync()
        {
            if (file is not { } item) return;
            try
            {
                var destination = await sheet.StorageProvider.SaveFilePickerAsync(new()
                {
                    SuggestedFileName = item.Name, DefaultExtension = "png",
                    FileTypeChoices = [new FilePickerFileType("PNG image") { Patterns = ["*.png"] }]
                });
                if (destination == null || token.IsCancellationRequested) return;
                await using var target = await destination.OpenWriteAsync();
                if (target.CanSeek) target.SetLength(0);
                await target.WriteAsync(Convert.FromBase64String(item.DataBase64));
            }
            catch (Exception ex) { sheet.Fail(ex); }
        }

        async Task DeleteAsync()
        {
            var id = ids[index];
            var confirm = new Sheet("Delete image", "Delete", 510, 310);
            confirm.Form.Children.Add(Ui.Label($"Delete {Path.GetFileName(id)} from this profile? Saved copies and chat history are kept."));
            confirm.Save = () => Task.Run(() => host.Images.Delete(id), token);
            if (!await confirm.OpenAsync(sheet, confirm.Cancel, token)) return;
            ids.RemoveAt(index);
            await LoadAsync(index);
        }

        bool configure;
        try
        {
            await LoadAsync(index);
            if (host != _host || chat != _current || _closing) return;
            configure = await sheet.OpenAsync(this, sheet.Cancel, token);
        }
        finally { bitmap?.Dispose(); }
        if (configure) await SettingsAsync(images: true);
    }
}
