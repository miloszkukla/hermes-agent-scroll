using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static bool IsSavedToolControl(string text)
    {
        var original = AttachedContext.Original(text);
        if (ToolControlCommand.Matches(original)) return true;
        if (!QueueCommand.IsCommand(original)) return false;
        try { return ToolControlCommand.Matches(QueueCommand.Parse(original).Text); }
        catch (ArgumentException) { return false; }
    }

    private async Task ToolControlsAsync(ChatViewModel chat)
    {
        var host = _host;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var draft = chat.Draft;
        var previous = chat.SavedText;
        var token = _lifetime.Token;
        bool Current() => _current == chat && _host == host && _gateway == null && chat.Id == id && !_closing &&
            !_checkingClose && !_settingsOpen && !chat.Busy && !chat.DraftConflict && !chat.WorkingElsewhere &&
            chat.HasComposer && !chat.IsGroup && !chat.Remote && !chat.RunsLocalModel && _live?.Chat != chat &&
            chat.Workspace == workspace && chat.Draft == draft && chat.SavedText == previous;
        bool CanSave() => Current() && chat.QueuePermit == null && !_open.Values.Any(c => c.Busy && !c.Remote);

        if (chat.Submitting || !Current() || previous != null && ToolControlCommand.Matches(previous))
        {
            chat.Warning = ToolControlCommand.Hint;
            return;
        }

        async Task<bool> Review(ApprovalRequest request, CancellationToken ct)
        {
            if (!CanSave()) return false;
            var sheet = new Sheet("Review tool permissions", "Save for profile", 670, 520);
            sheet.Form.Children.Add(Ui.Label(request.Description));
            sheet.Form.Children.Add(new SelectableTextBlock
            {
                Text = request.Details, FontFamily = Ui.Font("MonoFont"), TextWrapping = TextWrapping.Wrap, LineHeight = 22
            });
            return await sheet.OpenAsync(this, sheet.Cancel, ct) && CanSave();
        }

        chat.Submitting = true;
        try
        {
            chat.Warning = null;
            var command = ToolControlCommand.Parse(draft);
            if (command.ChangesPolicy && !CanSave())
                throw new InvalidOperationException("Wait for active turns to finish before changing permissions.");
            if (command.Kind == ToolControlKind.ManageMcp)
            {
                if (await ManageMcpAsync(host, chat, CanSave, token) && Current())
                    await RestoreCommandDraftAsync(chat, draft.TrimStart());
                return;
            }
            var report = await host.ReviewToolControlsAsync(command, id, workspace, Review, canUseDesktop: true, token: token);
            if (!Current()) return;
            if (report.Changed)
            {
                HideInspector();
                chat.ShowNotice($"Tool groups saved for profile {host.Profile.Name}. Future turns use the new permissions.");
            }
            else if (command.ChangesPolicy) chat.ShowNotice(report.Body);
            else await ShowTextAsync(report.Title, report.Body);
            if (Current()) await RestoreCommandDraftAsync(chat, draft.TrimStart());
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex) { if (Current()) chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }
    }
}
