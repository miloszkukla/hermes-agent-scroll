using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static string GoalText(SessionGoal? goal)
    {
        if (goal == null) return "No goal set. Use /goal OBJECTIVE or /goal set TEXT to save without running.";
        string text = $"{goal.Status}  ·  {goal.TurnsUsed}/{goal.MaxTurns} turns  ·  {goal.TotalTurns} total\n{goal.Objective}";
        if (goal.Contract != null) text += "\nCompletion contract\n" + goal.Contract.Describe();
        if (goal.Criteria.Count != 0)
            text += "\n" + string.Join('\n', goal.Criteria.Select((item, index) => $"{index + 1}. {item}"));
        if (goal.Reason != null) text += "\n" + goal.Reason;
        if (goal.WaitSeconds != null) text += $"\nSuggested wait  {goal.WaitSeconds}s. Resume manually.";
        return text;
    }

    private int ShowPlan(string id)
    {
        var plan = _host.SavedPlan(id);
        string text = plan == null ? "No saved plan." : plan.Items.Count == 0 ? $"Plan cleared at revision {plan.Revision}." :
            $"Plan · revision {plan.Revision}\n" +
            string.Join('\n', plan.Items.Select(item => $"[{item.Status}] {item.Id}  {item.Content}"));
        return Print(new { sessionId = id, plan }, text);
    }

    private int SessionGoalCommand(string id, string operation)
    {
        var goal = _host.CurrentGoal(id);
        switch (operation)
        {
            case "": case "status": case "show": break;
            case "pause" when goal != null:
                goal = _host.PauseGoal(id, goal.Revision);
                break;
            case "pause": throw new InvalidOperationException("No goal set.");
            default: throw new ArgumentException("Use sessions goal ID [pause]. Set, edit and run goals in an interactive chat.");
        }
        return Print(new { sessionId = id, goal }, GoalText(goal));
    }

    private async Task<bool> GoalAsync(Conversation chat, string action, string argument, CancellationToken token)
    {
        if (argument is "help" or "--help")
        {
            output.WriteLine(GoalCommand.Help);
            return true;
        }
        var command = GoalCommand.Parse(argument, action == "/subgoal");
        var goal = chat.Session == null ? null : _host.CurrentGoal(chat.Session.Id);
        if (command.Action == GoalAction.Show)
        {
            output.WriteLine(Clean(GoalText(goal)));
            return true;
        }
        if (command.Action == GoalAction.Contract)
        {
            if (!PrivateWriteTerminal || _editor is not { Recalled: false } || _args.Has("yes"))
                throw new InvalidOperationException(GoalContractRefusal);
            output.WriteLine(Clean(goal?.Contract?.Describe() ?? "No completion contract is saved."));
            return true;
        }
        bool run = command.Action is GoalAction.Start or GoalAction.Resume;
        if (run) _host.Pause.EnsureRunning();
        if (run && !CanAsk)
            throw new InvalidOperationException("Use an interactive terminal to review this goal before running.");
        if (run && (chat.Files.Count > 0 || !string.IsNullOrEmpty(chat.Skill)))
            throw new InvalidOperationException("Send or detach pending files and skills before running a goal.");
        if (chat.Session != null && run && chat.Model != null &&
            chat.Model != (_host.Store.Get(chat.Session.Id)?.Model ?? _host.Settings.Model))
            throw new InvalidOperationException("Use /model ID to select the model for this conversation before running a goal.");
        if (command.Action is GoalAction.Draft or GoalAction.ContractEdit || command.Contract != null ||
            goal?.Contract != null && command.Action is GoalAction.Start or GoalAction.Set or GoalAction.Resume or GoalAction.Clear)
            return await ContractGoalAsync(chat, command, goal, token);
        if (command.Action is GoalAction.Set or GoalAction.Start)
        {
            if (goal != null && !await ConfirmOnceAsync($"Replace the current goal and its criteria?\n{GoalText(goal)}", token))
                return true;
            _host.ValidateGoal(command.Text, []);
            chat.Session ??= _host.CreateChat(AgentHost.TitleFrom(command.Text), chat.Workspace, chat.Model);
        }
        if (chat.Session == null || goal == null && command.Action is not (GoalAction.Set or GoalAction.Start))
            throw new InvalidOperationException("Set a goal first with /goal OBJECTIVE.");
        string id = chat.Session.Id;
        if (command.Action == GoalAction.Clear && !await ConfirmOnceAsync("Clear this goal and its criteria?", token)) return true;
        var changed = command.Apply(_host, id, goal);
        if (!run || changed == null)
        {
            output.WriteLine(Clean(changed == null ? "Goal cleared." : GoalText(changed)));
            return true;
        }
        await RunTerminalGoalAsync(chat, command, changed, null, token);
        return true;
    }

    private async Task RunTerminalGoalAsync(Conversation chat, GoalCommand command, SessionGoal changed,
        TerminalGoalScreen? screen, CancellationToken token)
    {
        string id = changed.SessionId;
        string model = _host.Store.Get(id)?.Model ?? _host.Settings.Model;
        await RunTurnAsync(id, model, async (callbacks, ct) =>
        {
            Task<GoalOutcome?> Run(Hermes.Core.ApprovalHandler? approval) =>
                _host.RunGoalAsync(id, changed.Revision, callbacks with { Personality = chat.Personality, Approve = approval },
                ct, p =>
                {
                    if (p.Phase == GoalPhase.Acting)
                        diagnostics.WriteLine($"Goal turn {p.Goal.TurnsUsed}/{p.Goal.MaxTurns}");
                    else if (p.Phase == GoalPhase.Checking)
                        diagnostics.WriteLine("Checking goal…");
                    else
                        diagnostics.WriteLine(Clean(GoalText(p.Goal)));
                }, command.Action == GoalAction.Resume ? command.Turns : null);
            var result = changed.Contract == null ? await Run(callbacks.Approve) :
                await (screen ?? throw new InvalidOperationException(GoalContractRefusal))
                    .ReviewedAsync("goal_contract_run", Run, callbacks.Approve);
            return result == null ? "Goal paused. No turn started." : result.Answer?.Content ?? "";
        }, chat.First, token);
        chat.First = false;
    }
}
