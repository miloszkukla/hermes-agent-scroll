using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private static bool IsSavedRecoveryCommand(string text)
    {
        var original = AttachedContext.Original(text);
        if (FileRecoveryCommand.Matches(original)) return true;
        if (!QueueCommand.IsCommand(original)) return false;
        try { return FileRecoveryCommand.Matches(QueueCommand.Parse(original).Text); }
        catch (ArgumentException) { return false; }
    }

    private async Task FileRecoveryAsync(ChatViewModel chat, FileRecoveryCommand? choice = null, string? draft = null)
    {
        var host = _host;
        var id = chat.Id;
        var workspace = chat.Workspace;
        var original = chat.Draft;
        var saved = chat.SavedText;
        var files = chat.Files.ToArray();
        var token = _lifetime.Token;
        bool Current() => CanManageProfile(chat, host) && !token.IsCancellationRequested && !_settingsOpen &&
            !chat.BrowsingInput && !chat.BusyDraft && !chat.DraftConflict && !chat.WorkingElsewhere && !chat.HasBrowser && chat.Id == id &&
            chat.Workspace == workspace && chat.Draft == original && chat.SavedText == saved && chat.Files.SequenceEqual(files) &&
            chat.LocalQueue.Count == 0 && chat.QueuePermit == null;

        if (id == null || chat.Submitting || !Current() || draft != null && (draft != original ||
            FileRecoveryCommand.Matches(saved) || chat.PastedInput))
        {
            chat.Warning = FileRecoveryCommand.Hint;
            return;
        }

        chat.Submitting = true;
        chat.Warning = null;
        try
        {
            if (draft != null && !FileRecoveryCommand.TryParse(draft, out choice))
                throw new ArgumentException(FileRecoveryCommand.Usage);
            if (choice == null || choice.Action == FileRecoveryAction.List)
            {
                var entries = await Task.Run(() => host.RetainedVersions(id), token);
                if (!Current()) return;
                choice = await PickRetainedVersionAsync(entries, token);
            }
            if (choice?.Action == FileRecoveryAction.Compare && Current())
            {
                var version = await host.CompareRetainedAsync(id, choice.Id, token);
                if (!Current()) return;
                string? path = await CompareVersionAsync(this, version, token, retained: true);
                choice = path == null ? null : new FileRecoveryCommand(FileRecoveryAction.Save, choice.Id, path);
            }

            Task<bool> Review(ApprovalRequest request, CancellationToken ct) => OnDispatcherAsync(async () =>
            {
                if (!Current() || ct.IsCancellationRequested) return false;
                var (title, accept) = (choice?.Action, request.ToolName) switch
                {
                    (FileRecoveryAction.Retain, "retain_version") => ("Keep an earlier version", "Keep in profile"),
                    (FileRecoveryAction.Save, "save_retained") => ("Review a new file", "Create file"),
                    (FileRecoveryAction.Forget, "forget_retained") => ("Forget an earlier version", "Forget version"),
                    _ => throw new InvalidOperationException(FileRecoveryCommand.Hint)
                };
                var sheet = new Sheet(title, accept, 755, 640);
                sheet.Form.Children.Add(Ui.Label(request.Description, "section"));
                ShowReviewText(sheet, request.Details, "Review file recovery", 16);
                return await sheet.OpenAsync(this, sheet.Cancel, ct) && Current() && !ct.IsCancellationRequested;
            }, ct);

            if (choice != null && Current())
            {
                if (choice.Action == FileRecoveryAction.Retain)
                {
                    var retained = await Task.Run(() => host.RetainVersionAsync(id, choice.Id, choice.Path, Review, token), token);
                    if (Current()) chat.ShowNotice(retained == null ? "Nothing was kept." :
                        "Earlier version kept in this profile. Use /retained to compare or copy it.");
                }
                else
                {
                    var result = choice.Action switch
                    {
                        FileRecoveryAction.Save => await Task.Run(() =>
                            host.SaveRetainedAsync(id, choice.Id, choice.Path, Review, token), token),
                        FileRecoveryAction.Forget => await Task.Run(() =>
                            host.ForgetRetainedAsync(id, choice.Id, Review, token), token),
                        _ => throw new InvalidOperationException(FileRecoveryCommand.Usage)
                    };
                    if (Current())
                    {
                        if (result.IsError) chat.Warning = result.Content;
                        else
                        {
                            if (choice.Action == FileRecoveryAction.Save) HideInspector();
                            chat.ShowNotice(result.Content);
                        }
                    }
                }
            }
            if (draft != null && Current()) await RestoreCommandDraftAsync(chat, draft.TrimStart());
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex) { if (Current()) chat.Warning = Ui.Error(ex); }
        finally { chat.Submitting = false; }
    }

    private async Task<FileRecoveryCommand?> PickRetainedVersionAsync(IReadOnlyList<RetainedFileVersion> entries,
        CancellationToken token)
    {
        var sheet = new Sheet("Retained versions", null, 770, 680);
        sheet.Form.Children.Add(Ui.Label("Earlier files you chose to keep for this chat. A retained version stays in the unencrypted profile until you forget it. It prevents permanent chat deletion and is excluded from portable backups.", "muted"));
        if (entries.Count == 0)
            sheet.Form.Children.Add(Ui.Label("Use Keep in File history to retain an earlier version while its checkpoint is available."));
        FileRecoveryCommand? selected = null;
        foreach (var item in entries)
        {
            var details = new StackPanel { Spacing = 5 };
            details.Children.Add(Ui.Label(item.Path, "section"));
            details.Children.Add(Ui.Label($"Before {item.CreatedAt.LocalDateTime:g}   ·   {item.Bytes:N0} bytes"));
            details.Children.Add(Ui.Label($"Kept {item.RetainedAt.LocalDateTime:g}", "muted"));
            var id = new SelectableTextBlock
            {
                Text = item.Id, FontFamily = Ui.Font("MonoFont"), TextWrapping = TextWrapping.Wrap, FontSize = 12
            };
            AutomationProperties.SetName(id, "Retained version ID");
            details.Children.Add(id);
            Button Action(string label, FileRecoveryAction action)
            {
                var button = Ui.Button(label, (_, _) =>
                {
                    selected = new FileRecoveryCommand(action, item.Id, "");
                    sheet.Close(true);
                }, "outline");
                AutomationProperties.SetName(button, $"{label} {item.Path}, kept {item.RetainedAt.LocalDateTime:g}");
                return button;
            }
            var actions = Ui.Row(Action("Compare", FileRecoveryAction.Compare), Action("Forget…", FileRecoveryAction.Forget));
            sheet.Form.Children.Add(Ui.Columns(details, actions, "*,Auto"));
        }
        return await sheet.OpenAsync(this, sheet.Cancel, token) ? selected : null;
    }
}
