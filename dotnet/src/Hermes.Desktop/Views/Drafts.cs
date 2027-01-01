using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static (string Kind, string Id) DraftKey(ChatViewModel chat) => chat.RoomId != null
        ? ("room", chat.RoomId)
        : chat.Id != null ? ("chat", chat.Id) : ("new", "");

    private string DraftScope => _gateway?.ConnectionScope ?? "local";

    private void RestoreInput(ChatViewModel chat)
    {
        if (chat.DraftChecked || chat.ApiManaged) return;
        chat.DraftChecked = true;
        chat.SavedText = chat.Draft;
        if (!chat.Remote && chat.Id == null && chat.Draft.Length > 0)
            RestoreFolder(chat, FreshDraft.ReadLocation(_host.Profile, chat.Draft));
        chat.SavedWorkspace = chat.Workspace;
        if (chat.Files.Count != 0 || chat.Remote && chat.Draft.Length > 0) return;
        try
        {
            var (kind, id) = DraftKey(chat);
            if (SavedInputs.Take(_host.Profile, DraftScope, kind, id) is not { } saved) return;
            if (chat.Remote) chat.Draft = saved.Text;
            else if (chat.Id == null)
            {
                RestoreFolder(chat, chat.Draft.Length == 0 || chat.Workspace == saved.Workspace ? saved.Workspace : null);
                chat.SavedWorkspace = chat.Workspace;
            }
            foreach (var file in saved.Files) chat.Files.Add(file);
            if (saved.Unconfirmed)
                chat.Warning = "Recovered an unconfirmed submission. Check the conversation before sending again.";
        }
        catch (Exception ex)
        {
            chat.Warning = "Could not reopen the saved draft. " + Ui.Error(ex);
        }
    }

    private static void RestoreFolder(ChatViewModel chat, string? workspace)
    {
        if (workspace != null && (!Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace)))
        {
            chat.Warning = "The draft’s folder is unavailable. Choose a project before using its files.";
            workspace = null;
        }
        chat.Workspace = workspace;
    }

    private IEnumerable<ChatViewModel> DraftChats() => _open.Values
        .Concat(_rooms.Values.Select(room => room.Chat))
        .Append(_current).Append(_fresh).Append(OtherPane?.DataContext as ChatViewModel)
        .OfType<ChatViewModel>().Distinct();

    private SavedInput SnapshotInput(ChatViewModel chat)
    {
        var (kind, id) = DraftKey(chat);
        bool unconfirmed = chat.Submitting || chat.Id != null && _submissions.ContainsKey(chat.Id) ||
            chat.RoomId != null && _rooms.GetValueOrDefault(chat.RoomId)?.PendingId != null;
        return new SavedInput(kind, id, chat.Remote ? chat.Draft : "", chat.Files.ToArray(), unconfirmed,
            !chat.Remote && chat.Id == null ? chat.Workspace : null);
    }

    private async Task<bool> CanLeaveDraftsAsync(bool disconnect = false)
    {
        var chats = DraftChats().ToArray();
        foreach (var chat in chats)
            if (chat.SavingInput is { } saving) await saving;
        foreach (var chat in chats) await SaveDraftAsync(chat);
        var pending = chats.Where(c => c.Files.Count != 0 || c.Remote && c.Draft.Length != 0).ToArray();
        if (pending.Length == 0)
            return !disconnect || !chats.Any(c => c.Busy) ||
                await ConfirmAsync("Disconnect", "The gateway will keep running your active turns.", "Disconnect");

        var sheet = new Sheet("Unsent drafts", disconnect ? "Save and disconnect" : "Save and close", 590, 402);
        sheet.Cancel.Content = "Keep editing";
        sheet.Actions.Children.Insert(0, Ui.Button("Discard", (_, _) => sheet.Close(true), "flat"));
        sheet.Form.Children.Add(Ui.Label(_gateway == null
            ? "Local draft text is already saved. Keep unsent attachments on this device for the next time you open each chat?"
            : "Keep unsent text and attachments on this device for the next time you open each chat on this gateway? The gateway will keep running."));
        foreach (var chat in pending)
        {
            int files = chat.Files.Count;
            string description = files == 0 ? "Draft" : files == 1 ? "1 attachment" : $"{files} attachments";
            sheet.Form.Children.Add(Ui.Label($"{chat.Title}  ·  {description}", "section"));
        }
        sheet.Form.Children.Add(Ui.Label("Saved items are stored unencrypted in this profile until you reopen the chat. Nothing is sent.", "muted"));
        sheet.Save = () =>
        {
            SavedInputs.Save(_host.Profile, DraftScope, pending.Select(SnapshotInput));
            return Task.CompletedTask;
        };
        return await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);
    }
}
