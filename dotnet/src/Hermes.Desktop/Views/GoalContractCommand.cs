using Avalonia.Controls;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string GoalContractHint =
        "Type the goal command in an idle private chat with its usual model. Return to your draft and finish any pending work first.";

    private static bool IsSavedGoalControl(string text)
    {
        if (text.AsSpan().TrimStart() is not ['/', ..]) return false;
        var original = AttachedContext.Original(text);
        if (original.TrimStart().StartsWith("//", StringComparison.Ordinal)) return false;
        if (GoalCommand.IsContractControl(original)) return true;
        // Check arguments before a named skill or side command wraps them in a prompt.
        var parts = original.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && (GoalCommand.IsContractControl(parts[1]) ||
            Matches(parts[1], "--") && GoalCommand.IsContractControl(parts[1][2..]))) return true;
        if (!QueueCommand.IsCommand(original)) return false;
        try { return GoalCommand.IsContractControl(QueueCommand.Parse(original).Text); }
        catch (ArgumentException) { return false; }
    }

    private bool GoalEditorCurrent(ChatViewModel chat, AgentHost host) =>
        CanManageProfile(chat, host) && !_settingsOpen && !chat.DraftConflict && !chat.WorkingElsewhere &&
        !chat.HasReplyTarget && !chat.HasBrowser && !chat.BrowsingInput && !chat.BusyDraft &&
        chat.LocalQueue.Count == 0 && chat.QueuePermit == null && chat.SavingInput is not { IsCompleted: false } &&
        _ownedJobs.Count == 0 && _sideQuestion?.Running != true;

    private async Task GoalContractCommandAsync(ChatViewModel chat)
    {
        var host = _host;
        var draft = chat.Draft;
        var source = draft.Trim();
        if (!GoalCommand.IsContractControl(source) || !GoalEditorCurrent(chat, host) || chat.Submitting || chat.PastedInput ||
            IsSavedGoalControl(chat.SavedText ?? "") || AttachedContext.IsExpanded(source))
        {
            chat.Warning = GoalContractHint;
            return;
        }

        GoalCommand command;
        try { command = GoalCommand.Parse(source["/goal".Length..]); }
        catch (ArgumentException ex) { chat.Warning = ex.Message; return; }
        var goal = chat.Id == null ? null : host.CurrentGoal(chat.Id);
        if (command.Action == GoalAction.Contract)
        {
            await ShowTextAsync("Completion contract", goal?.Contract is { } contract
                ? $"{goal.Objective}\n\n{contract.Describe()}" : "This chat has no completion contract.");
        }
        else
        {
            if (command.Action == GoalAction.ContractEdit && goal == null)
            {
                chat.Warning = "Set a goal before editing its completion contract.";
                return;
            }
            if (command.Action != GoalAction.ContractEdit && command.Action != GoalAction.Draft && command.Contract == null ||
                command.Action == GoalAction.Draft && (chat.Files.Count != 0 || chat.NeedsProviderReview ||
                    WorkspaceReferences.HasReferences(source)))
            {
                chat.Warning = "Use an objective in plain text without files, references or model changes.";
                return;
            }
            var saved = await ReviewGoalAsync(chat, goal, command, null, this);
            if (host != _host || _current != chat || chat.Draft != draft || _closing) return;
            if (saved != null && command.Action == GoalAction.Start)
            {
                await RestoreCommandDraftAsync(chat, "/goal");
                await StartGoalAsync(chat, saved);
                return;
            }
        }
        if (host == _host && _current == chat && chat.Draft == draft && !_closing)
            await RestoreCommandDraftAsync(chat, "/goal " + source[5..].TrimStart().Split(' ')[0]);
    }

    private async Task<bool> ConfirmGoalChatAsync(Window parent, CancellationToken token)
    {
        var blank = new Sheet("Create a chat for this goal?", "Create chat", 490, 300);
        blank.Form.Children.Add(Ui.Label("An empty chat named New chat will remain even if you decline or cancel. " +
            "This step sends nothing to a provider. You’ll review each later action separately."));
        return await blank.OpenAsync(parent, blank.Cancel, token, this);
    }
}
