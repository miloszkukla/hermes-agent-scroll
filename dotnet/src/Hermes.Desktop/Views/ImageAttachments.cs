using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    // Older drafts and queues may contain a command entered before this client reserved it.
    private static bool IsSavedImageCommand(string text)
    {
        var original = AttachedContext.Original(text);
        if (ImageCommand.Matches(original)) return true;
        if (!QueueCommand.IsCommand(original)) return false;
        try { return ImageCommand.Matches(QueueCommand.Parse(original).Text); }
        catch (ArgumentException) { return false; }
    }

    private async Task StageImageAsync(ChatViewModel chat)
    {
        var host = _host;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var draft = chat.Draft;
        var previous = chat.SavedText;
        var files = chat.Files.ToArray();
        bool Current() => _current == chat && _host == host && _gateway == null && chat.Id == id && !_closing &&
            !_checkingClose && !chat.Busy && !chat.DraftConflict && !chat.WorkingElsewhere && chat.HasComposer &&
            !chat.IsGroup && !chat.Remote && !chat.RunsLocalModel && _live?.Chat != chat &&
            chat.Workspace == workspace && chat.Draft == draft && chat.SavedText == previous && chat.Files.SequenceEqual(files);

        if (chat.Submitting || !Current() || string.IsNullOrWhiteSpace(workspace))
        {
            chat.Warning = ImageCommand.Hint;
            return;
        }
        if (previous != null && ImageCommand.Matches(previous))
        {
            chat.Warning = "Clear the restored image command and type it again. Nothing was opened.";
            return;
        }

        chat.Submitting = true;
        try
        {
            chat.Warning = null;
            if (files.Length >= Attachments.Limit) throw new InvalidOperationException("Attach up to five files per turn.");
            var image = await host.ReadWorkspaceImageAsync(id, draft, workspace, _lifetime.Token);
            if (!Current()) return;
            AttachToDraft(image.File);
            await RestoreCommandDraftAsync(chat, draft.TrimStart());
            chat.ShowNotice($"Attached {image.Description}. Select the attachment to preview before sending.");
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex) { if (Current()) chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }
    }
}
