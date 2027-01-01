using System.Text;
using Hermes.Application;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string WorktreeRefusal =
        "Use worktree in a private local terminal or at the idle prompt of a private chat. Nothing was sent or changed.";
    private const string WorktreeUsage =
        "Use worktree list, audit [ID], new NAME or prune --dry-run. No worktrees can be removed.";

    internal static void GuardWorktreeControl(string text)
    {
        if (ControlReason(text, null) == WorktreeRefusal) throw new ArgumentException(WorktreeRefusal);
    }

    private (string Action, string Target) WorktreeArguments(string? arguments)
    {
        var (action, target) = arguments == null ? (_args.Action, _args.At(2) ?? "") : SplitCommand(arguments);
        action = WorktreeCommand.Action(action);
        if (arguments == null)
        {
            if (_args.At(3) != null || _args.At(1) == "" || _args.At(2) == "") throw new ArgumentException(WorktreeUsage);
            foreach (var key in _args.Keys)
            {
                if (key is "home" or "profile" or "workspace" or "access" or "chat-only" or "read-only" or "yes") continue;
                if (key == "dry-run" && action == "prune" && target.Length == 0) continue;
                throw new ArgumentException(WorktreeUsage);
            }
            if (_args.Has("dry-run")) target = "--dry-run";
            else if (action == "prune") throw new ArgumentException(WorktreeUsage);
        }

        if (action == "prune" && target == "-n") target = "--dry-run";
        bool valid = action switch
        {
            "list" => target.Length == 0,
            "audit" => target is "" or "main" || target.StartsWith("linked/", StringComparison.Ordinal) &&
                target.Length is > 7 and <= 262 && target[7] != '.' && target.AsSpan(7).IndexOfAny('/', '\\', ':') < 0 &&
                !target.Any(UnsafePreviewCharacter),
            "new" => target.Length is > 0 and <= 40 && char.IsAsciiLetterOrDigit(target[0]) &&
                target.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !target.EndsWith('.') &&
                !target.EndsWith(".lock", StringComparison.OrdinalIgnoreCase),
            "prune" => target == "--dry-run",
            _ => false
        };
        return valid ? (action, target) : throw new ArgumentException(WorktreeUsage);
    }

    private async Task<int> WorktreeAsync(CancellationToken token, Conversation? chat = null, string? arguments = null)
    {
        var (action, target) = WorktreeArguments(arguments);
        string? selected = chat == null ? _args.Get("workspace") ?? _host.Settings.Workspace :
            chat.SelectedWorkspace ? chat.Workspace : null;
        if (string.IsNullOrWhiteSpace(selected) || selected.StartsWith("//", StringComparison.Ordinal) ||
            selected.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("Select a local checkout root with --workspace DIR or /workspace DIR first.");
        string workspace = Path.GetFullPath(selected);
        bool fromDefault = chat?.Session == null && !_args.Has("workspace") && !_args.Has("project") &&
            selected == _host.Settings.Workspace;
        var service = _host.Worktrees;
        WorktreeCreation? review = null;
        CheckAccess(token);
        if (chat == null) UseEditor();
        try
        {
            if (action == "new")
            {
                review = await service.ReviewCreateAsync(workspace, target, token);
                var created = await service.CreateAsync(review, Approve, token);
                if (created == null) return Declined();
                output.WriteLine(Clean($"Created locked, detached checkout   {created.Id}\n{created.Path}\n" +
                    $"Base commit   {created.Commit}\nYour selected workspace and chat have not changed."));
                return 0;
            }

            if (action == "audit")
            {
                var audit = await service.AuditAsync(workspace, target.Length == 0 ? null : target, Approve, token);
                CheckAccess(token);
                var text = new StringBuilder("Local worktree audit");
                DescribeWorktree(text, audit.Worktree);
                text.Append($"\nStaged   {Count(audit.Staged)}   Unstaged   {Count(audit.Unstaged)}   Untracked   {Count(audit.Untracked)}");
                text.Append("\nRemote and merge status were not checked.");
                output.WriteLine(Clean(text.ToString()));
                return audit.Worktree.State is WorktreeState.Clean or WorktreeState.Changed ? 0 : 1;
            }

            var report = await service.ListAsync(workspace, Approve, token);
            CheckAccess(token);
            var listing = new StringBuilder(action == "prune" ? "Prune dry run   •   registry only" : "Worktree registry");
            listing.Append("\nRepository   ").Append(report.Repository);
            if (!report.Complete) listing.Append("\nIncomplete registry. Some checkouts could not be verified.");
            foreach (var issue in report.Issues) listing.Append('\n').Append(issue);
            foreach (var entry in report.Worktrees) DescribeWorktree(listing, entry);
            listing.Append("\nUse worktree audit ID to check one checkout for local changes.");
            if (action == "prune")
                listing.Append("\nNo sibling paths were visited. Removal eligibility is unknown. No registrations or checkouts were removed.");
            output.WriteLine(Clean(listing.ToString()));
            return report.Complete ? 0 : 1;
        }
        catch (GitWorktreeDeclinedException) { return Declined(); }

        void CheckAccess(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!LocalTerminal || chat != null && (!PrivateWriteTerminal || chat.Workspace != selected ||
                chat.Session != null && (_host.Store.Get(chat.Session.Id) is not { ApiManaged: false, Archived: false } current ||
                    current.Workspace != selected)))
                throw new InvalidOperationException(WorktreeRefusal);
            var saved = _host.Profile.Load();
            if (fromDefault && (saved.Workspace != selected || _host.Settings.Workspace != selected))
                throw new InvalidOperationException("The selected folder changed. Select the checkout again.");
            if (!Allowed(_host.Settings) || !Allowed(saved))
                throw new InvalidOperationException(action == "new"
                    ? "Creating a worktree requires Ask access and the Files toolset."
                    : "Worktree inspection requires Ask or ReadOnly access and the Files toolset.");
            if (action == "new") _host.Pause.EnsureRunning();
        }

        bool Allowed(Preferences settings) => settings.Allows(Toolset.Files) &&
            (settings.Access == AccessMode.Ask || action != "new" && settings.Access == AccessMode.ReadOnly);

        async Task<bool> Approve(ApprovalRequest request, CancellationToken cancellation)
        {
            bool expected = request.ToolName switch
            {
                "create_worktree" => action == "new" && request == review?.Approval,
                "inspect_worktree_registry" => action != "new",
                "audit_worktree" => action == "audit" && target.Length != 0,
                _ => false
            };
            if (!expected) return false;
            CheckAccess(cancellation);
            diagnostics.WriteLine(Clean($"Profile   {_host.Profile.Name}"));
            if (!await ApproveTerminalSelectionAsync(request, cancellation)) return false;
            CheckAccess(cancellation);
            return true;
        }

        int Declined()
        {
            diagnostics.WriteLine("Worktree request declined or unavailable. No checkout was created.");
            return 1;
        }

        static string Count(int? value) => value?.ToString() ?? "unknown";
    }

    private static void DescribeWorktree(StringBuilder text, WorktreeInfo item)
    {
        string locked = item.Locked switch { true => "locked", false => "unlocked", null => "lock unknown" };
        string branch = item.Branch ?? (item.Commit == null ? "branch unknown" : "detached");
        text.Append("\n\n").Append(item.Id);
        if (item.Current) text.Append("   •   selected");
        text.Append($"   •   {item.State}   •   {locked}\n{item.Path ?? "Path unavailable"}\n{branch}   {item.Commit ?? "commit unknown"}");
        if (item.Note != null) text.Append('\n').Append(item.Note);
    }
}
