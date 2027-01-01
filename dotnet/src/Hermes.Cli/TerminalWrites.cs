using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string WriteControlRefusal =
        "Type memory and skill review commands at the idle prompt of a private local chat. Nothing was sent or changed.";

    // Recognize malformed commands too. Optional prefixes such as /q and /s cannot turn
    // review controls into ordinary model input or route them to a connected owner.
    internal static bool IsWriteControl(string? line) => ControlReason(line, null) != null;
    internal static bool IsGoalInput(string? line) => ControlReason(line, null) == GoalContractRefusal;
    private string? WriteControlReason(string? line, bool allowNavigation = false) => ControlReason(line, this, allowNavigation);

    private static string? ControlReason(string? line, CliApplication? owner, bool allowNavigation = false)
    {
        if (HasLiveInvitation(line)) return InvitationRefusal;
        if (line == null || !line.AsSpan().TrimStart().StartsWith("/")) return null;
        if (QueueCommand.IsCommand(line))
        {
            allowNavigation = false;
            try { line = QueueCommand.Parse(line).Text; }
            catch (ArgumentException) { return null; }
        }
        var (action, argument) = SplitCommand(line);
        if (GoalCommand.IsContractControl(line) || action is "/btw" or "/bg" or "/background" or "/review" &&
            GoalCommand.IsContractControl(argument)) return GoalContractRefusal;
        if (!allowNavigation && action is "/debug" or "/version" or "/v" or "/redraw" or "/palette") return IdleCommandHint;
        if (IsTemplateCommand(action)) return TemplateControlRefusal;
        if (action == "/curator") return CuratorRefusal;
        if (action == "/autoprune") return RetentionRefusal;
        if (action == "/plugins") return PluginRefusal;
        if (action is "/copy" or "/paste") return ClipboardRefusal;
        if (action is "/platforms" or "/platform" or "/gateway") return PlatformRefusal;
        if (action == "/image") return ImageCommand.Hint;
        if (ToolControlCommand.Matches(action)) return ToolControlCommand.Hint;
        if (FileRecoveryCommand.Matches(action)) return FileRecoveryCommand.Hint;
        if (action == "/busy") return BusyInputSettings.PrivateOnly;
        if (action is "/handoff" or "/sethome" or "/set-home" or "/topic") return TransferRefusal;
        if (action == "/moa") return MixtureRefusal;
        if (action == "/worktree") return WorktreeRefusal;
        if (action == "/discard") return DiscardRefusal;
        if (action == "/live") return LiveRefusal;
        if (action == "/browser") return BrowserRefusal;
        if (action == "/fast") return FastRefusal;
        if (action is "/model" or "/reasoning") return ModelControlRefusal;
        if (action == "/billing") return BillingRefusal;
        if (action is "/status" or "/usage" && argument.Length != 0) return ReportArgumentsRefusal;
        if (action is "/verbose" or "/focus") return ProgressRefusal;
        if (action == "/bundles" || owner?.IsBundleControl(action) == true) return BundleRefusal;
        try { return WriteCommand.Parse(action, argument) != null ? WriteControlRefusal : null; }
        catch (ArgumentException) { return WriteControlRefusal; }
    }

    private void GuardWriteControl(string? line)
    {
        if (WriteControlReason(line) is { } refusal) throw new ArgumentException(refusal);
    }

    private static void GuardUnreviewedReplay(string text)
    {
        var reason = ControlReason(text, null);
        if (reason == ToolControlCommand.Hint) throw new ArgumentException(reason);
        if (reason == FileRecoveryCommand.Hint) throw new ArgumentException(reason);
        if (reason == GoalContractRefusal) throw new ArgumentException(reason);
        if (reason is CuratorRefusal or RetentionRefusal or MixtureRefusal or WorktreeRefusal or DiscardRefusal or TransferRefusal or LiveRefusal or InvitationRefusal or FastRefusal or ClipboardRefusal or PluginRefusal or BillingRefusal or PlatformRefusal or ImageCommand.Hint or BrowserRefusal or ReportArgumentsRefusal or ProgressRefusal or ModelControlRefusal or BusyInputSettings.PrivateOnly)
            throw new ArgumentException(reason);
    }

    private bool PrivateWriteTerminal => CanReviewLocalInput && LocalTerminal && !_args.Has("gateway") &&
        _editor?.LiteralInput != true && _editor?.RestoredSteering != true;

    private static string WriteModeText(WriteMode mode) => mode.Enabled
        ? $"/{mode.Area} approval is on. Model proposals wait for your review."
        : $"/{mode.Area} approval is off. Ordinary live approval rules apply.";

    private void WriteHint(string area)
    {
        if (!PrivateWriteTerminal) return;
        int count = _host.PendingWrites(area).Count;
        diagnostics.WriteLine($"{WriteModeText(_host.GetWriteMode(area))}   /{area} pending   •   {count} awaiting review");
    }

    private static string WriteLabel(PendingWrite item) =>
        $"{item.Id}   {item.Status}   {item.Origin}   {item.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}";

    private async Task ReviewWritesAsync(WriteCommand command, CancellationToken token)
    {
        if (!PrivateWriteTerminal) throw new InvalidOperationException(WriteControlRefusal);
        token.ThrowIfCancellationRequested();
        string area = command.Area;
        string profile = $"Profile   {Clean(_host.Profile.Name)}   •   {area}";
        if (command.Action == WriteAction.Mode)
        {
            var current = _host.GetWriteMode(area);
            if (command.Enabled is { } enabled && current.Enabled != enabled)
            {
                string change = enabled
                    ? "Hold future model proposals for review before changing these files?"
                    : "Return future proposals to ordinary live approval rules?";
                var request = new Hermes.Core.ApprovalRequest("change_write_mode", change,
                    $"{profile}\n{WriteModeText(current)}\nExisting proposals stay in the inbox.");
                if (!await ApproveTerminalSelectionAsync(request, token))
                {
                    diagnostics.WriteLine("Review mode change declined.");
                    return;
                }
                token.ThrowIfCancellationRequested();
                current = _host.SetWriteMode(current, enabled);
            }
            diagnostics.WriteLine(WriteModeText(current));
            return;
        }
        if (command.Action == WriteAction.Pending)
        {
            var items = _host.PendingWrites(area);
            diagnostics.WriteLine($"{profile}\n{WriteModeText(_host.GetWriteMode(area))}");
            if (items.Count == 0) diagnostics.WriteLine($"No {area} proposals awaiting review.");
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                diagnostics.WriteLine(Clean(WriteLabel(item)));
            }
            diagnostics.WriteLine($"Use /{area} diff ID, /{area} approve ID or /{area} reject ID.");
            return;
        }

        // Freeze the IDs, origin and status, never a moving query. A competing decision,
        // refusal or uncertain publication stops the batch before reading the next item.
        if (command.Id == "all")
        {
            var initial = _host.PendingWrites(area).ToArray();
            if (initial.Length == 0) diagnostics.WriteLine($"No {area} proposals awaiting review.");
            for (int i = 0; i < initial.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var review = _host.ReviewWrite(area, initial[i].Id);
                if (review.Item != initial[i])
                    throw new InvalidOperationException("The selected proposal changed. Read the pending list again.");
                diagnostics.WriteLine($"Review {i + 1} of {initial.Length}. Decline to stop here.");
                if (!await ReviewOneWriteAsync(review, command.Action, profile, token)) break;
            }
        }
        else await ReviewOneWriteAsync(_host.ReviewWrite(area, command.Id!), command.Action, profile, token);
    }

    private async Task<bool> ReviewOneWriteAsync(WriteReview review, WriteAction action, string profile,
        CancellationToken token)
    {
        var item = review.Item;
        bool interrupted = item.Status == WriteStatus.Interrupted;
        bool apply = action == WriteAction.Approve;
        string details = $"{profile}\n{WriteLabel(item)}\n\n{review.Content}";
        if (interrupted)
            details += "\nA previous attempt was interrupted. Check for partial changes. Dismissing cannot undo them.";
        if (action == WriteAction.Diff || !(apply ? review.CanApply : review.CanDiscard))
        {
            PrintTerminalPreview(details);
            if (action != WriteAction.Diff)
                diagnostics.WriteLine("This operation is unavailable for the selected proposal. No decision made.");
            return false;
        }

        string question = apply ? "Apply these exact changes?" : interrupted
            ? "Dismiss the interruption report without undoing any file changes?" : "Reject this proposal without applying it?";
        string verb = apply ? "apply" : interrupted ? "dismiss" : "reject";
        if (!await ApproveTerminalSelectionAsync(new(verb + "_write", question, details), token))
        {
            diagnostics.WriteLine("No decision made. Review stopped.");
            return false;
        }
        token.ThrowIfCancellationRequested();
        var state = await _host.DecideWriteAsync(review, apply, token);
        string outcome = state switch
        {
            WriteStatus.Applied => "Applied the reviewed changes.",
            WriteStatus.Rejected => "Rejected the proposal. No files changed.",
            WriteStatus.Dismissed => "Dismissed the report. Previous file changes remain.",
            WriteStatus.Conflict => "Conflict. Nothing applied. Inspect the current files before proposing another change.",
            WriteStatus.Interrupted => "Interrupted. Some files may have changed. Inspect the files and the pending report.",
            _ => "The decision is unconfirmed. Inspect the pending list before continuing."
        };
        diagnostics.WriteLine($"{item.Id}   {outcome}");
        return apply ? state == WriteStatus.Applied : state == (interrupted ? WriteStatus.Dismissed : WriteStatus.Rejected);
    }
}
