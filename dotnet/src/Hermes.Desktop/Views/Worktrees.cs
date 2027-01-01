using Avalonia.Automation;
using Avalonia.Controls;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Tools;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string WorktreeQueueWarning =
        "Use /worktree in an idle private chat with an empty queue. Nothing was queued or sent.";
    private const string WorktreeUsage =
        "Use /worktree list, audit [ID], new [NAME] or prune --dry-run. No worktrees will be removed.";

    private async Task WorktreeAsync(ChatViewModel chat, string? draft = null)
    {
        if (chat.Submitting) return;
        var host = _host;
        if (!CanManageProfile(chat, host) || chat.DraftConflict || chat.LocalQueue.Count != 0)
        {
            chat.Warning = WorktreeQueueWarning;
            return;
        }
        if (chat.Workspace is not { Length: > 0 } workspace)
        {
            chat.Warning = "Select the top folder of a local Git checkout first.";
            return;
        }

        string original = chat.Draft;
        string? id = chat.Id;
        bool fromDefault = id == null && workspace == host.Settings.Workspace;
        var token = _lifetime.Token;
        bool Current() => CanManageProfile(chat, host) && chat.Draft == original && chat.Workspace == workspace &&
            chat.Id == id && !chat.DraftConflict && chat.LocalQueue.Count == 0 && !token.IsCancellationRequested;
        bool Allowed(Preferences settings, bool create) => settings.Allows(Toolset.Files) &&
            (settings.Access == AccessMode.Ask || !create && settings.Access == AccessMode.ReadOnly);
        void Check(bool create)
        {
            token.ThrowIfCancellationRequested();
            var saved = host.Profile.Load();
            if (!Current() || fromDefault && (saved.Workspace != workspace || host.Settings.Workspace != workspace) ||
                id != null && (host.Store.Get(id) is not { ApiManaged: false, Archived: false } row || row.Workspace != workspace))
                throw new InvalidOperationException("The selected chat or project changed. Inspect the worktrees again.");
            if (!Allowed(host.Settings, create) || !Allowed(saved, create))
                throw new InvalidOperationException(create
                    ? "Use Ask permissions and enable Files to create a worktree."
                    : "Use Read Only or Ask permissions and enable Files to inspect worktrees.");
            if (create) host.Pause.EnsureRunning();
        }

        chat.Submitting = true;
        chat.Warning = null;
        try
        {
            var fields = draft?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
            var action = WorktreeCommand.Action(fields.ElementAtOrDefault(1) ?? "");
            var target = fields.ElementAtOrDefault(2);
            if (fields.Length > 3 || !(action switch
            {
                "list" => target == null,
                "prune" => target is "--dry-run" or "-n",
                "audit" or "new" => true,
                _ => false
            })) throw new ArgumentException(WorktreeUsage);
            WorktreeCreation? plan = null;
            Task<bool> Approve(ApprovalRequest request, CancellationToken cancellation) =>
                OnDispatcherAsync(async () =>
                {
                    bool create = request.ToolName == "create_worktree";
                    bool expected = request.ToolName switch
                    {
                        "create_worktree" => action == "new" && request == plan?.Approval,
                        "inspect_worktree_registry" => action != "new",
                        "audit_worktree" => action == "audit" && target != null,
                        _ => false
                    };
                    if (!expected || !Current() || cancellation.IsCancellationRequested) return false;
                    Check(create);
                    var sheet = create ? new Sheet("Review new worktree", "Create worktree", 805, 695)
                        : new Sheet("Review Git access", "Inspect once", 750, 610);
                    sheet.Form.Children.Add(Ui.Label(request.Description, "section"));
                    sheet.Form.Children.Add(Ui.Label(create
                        ? "Only committed files from local HEAD will be copied. The new checkout stays locked and detached. This chat keeps its current project."
                        : "This operation needs access outside the selected checkout. Review the paths before allowing it.", "muted"));
                    ShowReviewText(sheet, request.Details, "Worktree review", create ? 18 : 14);
                    if (!await sheet.OpenAsync(this, sheet.Cancel, cancellation) || cancellation.IsCancellationRequested) return false;
                    Check(create);
                    return true;
                }, cancellation);

            Check(action == "new");
            if (action is not ("new" or "audit"))
            {
                var report = await host.Worktrees.ListAsync(workspace, Approve, token);
                Check(false);
                (action, target) = await BrowseWorktreesAsync(report, action == "prune",
                    Allowed(host.Settings, true) && Allowed(host.Profile.Load(), true) && !host.Pause.IsPaused, token);
            }
            if (action == "audit")
            {
                Check(false);
                var audit = await host.Worktrees.AuditAsync(workspace, target, Approve, token);
                Check(false);
                await ShowWorktreeAuditAsync(audit, token);
            }
            else if (action == "new")
            {
                Check(true);
                if (target == null)
                {
                    var sheet = new Sheet("New worktree", "Review files", 545, 330);
                    var name = Ui.Input(null, "Checkout name");
                    sheet.Form.Children.Add(Ui.Field("Name", name,
                        "Use 1–40 letters, numbers, dashes, underscores or dots. Start with a letter or number."));
                    sheet.Form.Children.Add(Ui.Label("Review a detached copy under .worktrees in this project. Nothing is written before approval.", "muted"));
                    if (!await sheet.OpenAsync(this, name, token)) return;
                    target = name.Text?.Trim() ?? "";
                    Check(true);
                }
                plan = await host.Worktrees.ReviewCreateAsync(workspace, target, token);
                Check(true);
                var created = await host.Worktrees.CreateAsync(plan, Approve, token);
                if (created == null || !Current()) return;
                chat.ShowNotice("Created a locked, detached checkout. Your current project is unchanged.");
                var result = new Sheet("Worktree created", null, 640, 430);
                DescribeWorktree(result, created);
                result.Form.Children.Add(Ui.Label("Choose this folder as the project in a new chat when you want to work there. Closing this chat keeps the checkout.", "muted"));
                result.Actions.Children.Insert(0, Ui.Button("Copy path", (sender, _) =>
                    Run(() => Ui.CopyAsync((Button)sender!, plan.Path)), "outline"));
                await result.OpenAsync(this, result.Cancel, token);
            }
            if (draft != null && Current()) await RestoreCommandDraftAsync(chat, draft.TrimStart());
        }
        catch (GitWorktreeDeclinedException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_host == host && !_closing) chat.Warning = Ui.Error(ex);
        }
        finally { chat.Submitting = false; }
    }

    private async Task<(string Action, string? Target)> BrowseWorktreesAsync(WorktreeReport report, bool preview,
        bool canCreate, CancellationToken token)
    {
        var sheet = new Sheet(preview ? "Worktree registry preview" : "Git worktrees", null, 750, 620);
        sheet.Form.Children.Add(Ui.Label(report.Repository, "section"));
        sheet.Form.Children.Add(Ui.Label(preview
            ? "Registry only. No sibling checkout was opened. This preview cannot establish whether a worktree can be removed. Nothing will be deleted."
            : "Listing checks registrations only. Use Audit to inspect local changes in one checkout.", "muted"));
        if (!report.Complete)
            sheet.Form.Children.Add(Ui.Label("Some registrations could not be verified.", "error"));
        foreach (var issue in report.Issues) sheet.Form.Children.Add(Ui.Label(issue, "muted"));
        string action = "";
        string? target = null;
        foreach (var row in report.Worktrees)
        {
            sheet.Form.Children.Add(new Separator());
            Button? audit = null;
            if (!preview && row.State != WorktreeState.Unknown)
            {
                audit = Ui.Button("Audit", (_, _) =>
                {
                    action = "audit";
                    target = row.Id;
                    sheet.Close(true);
                }, "outline");
                AutomationProperties.SetName(audit, "Audit " + row.Id);
            }
            DescribeWorktree(sheet, row, audit);
        }
        if (!preview && canCreate && report.Complete && report.Worktrees.Any(row => row.Main && row.Current))
            sheet.Actions.Children.Insert(0, Ui.Button("New worktree", (_, _) =>
            {
                action = "new";
                sheet.Close(true);
            }, "primary"));
        await sheet.OpenAsync(this, sheet.Cancel, token);
        return (action, target);
    }

    private static void DescribeWorktree(Sheet sheet, WorktreeInfo row, Button? button = null)
    {
        var title = Ui.Label(row.Id + (row.Current ? "   ·   CURRENT" : "") + (row.Locked == true ? "   ·   LOCKED" : ""), "signal");
        sheet.Form.Children.Add(button == null ? title : Ui.Columns(title, button, "*,Auto"));
        if (row.Path != null) sheet.Form.Children.Add(Ui.Label(row.Path, "section"));
        string branch = row.Branch ?? (row.Commit == null ? "Branch unknown" : "Detached");
        sheet.Form.Children.Add(Ui.Label($"{row.State}   ·   {branch}" + (row.Commit == null ? "" : $"   ·   {row.Commit}"), "muted"));
        if (row.Note != null) sheet.Form.Children.Add(Ui.Label(row.Note, "muted"));
    }

    private async Task ShowWorktreeAuditAsync(WorktreeAudit audit, CancellationToken token)
    {
        var sheet = new Sheet("Worktree audit", null, 680, 460);
        DescribeWorktree(sheet, audit.Worktree);
        sheet.Form.Children.Add(new Separator());
        foreach (var (label, count) in new[] { ("Staged", audit.Staged), ("Unstaged", audit.Unstaged), ("Untracked", audit.Untracked) })
            sheet.Form.Children.Add(Ui.Columns(Ui.Label(label), Ui.Label(count?.ToString("N0") ?? "Unknown", "section"), "*,Auto"));
        sheet.Form.Children.Add(Ui.Label("Only local changes were checked. No remote, push or merge status was verified.", "muted"));
        await sheet.OpenAsync(this, sheet.Cancel, token);
    }
}
