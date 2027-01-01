using Avalonia.Controls;
using Avalonia.Layout;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task GoalCommandAsync(ChatViewModel chat, string action, string? value)
    {
        if (value is "help" or "--help")
        {
            await ShowTextAsync("Goal commands", GoalCommand.Help);
            return;
        }
        var command = GoalCommand.Parse(value ?? "", action == "/subgoal");
        if (command.Action is GoalAction.Start or GoalAction.Show)
        {
            await ManageGoalAsync(chat, command.Action == GoalAction.Start ? command : null);
            return;
        }
        if (chat.Id == null && command.Action != GoalAction.Set)
            throw new InvalidOperationException("Set a goal first with /goal OBJECTIVE.");
        var host = _host;
        var goal = chat.Id == null ? null : host.CurrentGoal(chat.Id);
        if (command.Action == GoalAction.Set && goal?.Contract != null)
        {
            await ReviewGoalAsync(chat, goal, command, [], this);
            return;
        }
        if (goal != null && command.Action is GoalAction.Set or GoalAction.Clear or GoalAction.ClearCriteria)
        {
            var title = command.Action switch
            {
                GoalAction.ClearCriteria => "Clear all criteria?",
                GoalAction.Clear => "Clear this goal?",
                _ => "Replace this goal and its criteria?"
            };
            string prior = goal.Contract == null ? goal.Objective : goal.Objective + "\n\n" + goal.Contract.Describe();
            if (!await ConfirmAsync(title, prior, command.Action == GoalAction.Set ? "Replace" : "Clear")) return;
        }
        if (host != _host || _current != chat || chat.Busy || chat.Submitting) return;
        if (chat.Id == null)
        {
            host.ValidateGoal(command.Text, []);
            if (!PrepareLocalChat(chat, AgentHost.TitleFrom(command.Text))) return;
        }
        chat.Goal = command.Apply(host, chat.Id!, goal);
        if (command.Action == GoalAction.Resume)
            await StartGoalAsync(chat, chat.Goal!, command.Turns);
        else
            await RefreshAsync();
    }

    private async Task StartGoalAsync(ChatViewModel chat, SessionGoal goal, int? additionalTurns = null)
    {
        if (await CanStartAutomationAsync(chat, goal.SessionId))
            await RunLocalTurnsAsync(chat, goal: goal, additionalTurns: additionalTurns);
    }

    private async Task<bool> CanStartAutomationAsync(ChatViewModel chat, string id)
    {
        if (_current != chat || chat.Id != id || !chat.CanPost || chat.Busy || chat.Submitting || _closing) return false;
        if (string.IsNullOrWhiteSpace(chat.Model))
        {
            await SetUpModelAsync();
            return false;
        }
        if (_host.ReviewProvider(id).NeedsConfirmation)
        {
            chat.NeedsProviderReview = true;
            await ChooseModelAsync();
            return false;
        }
        return true;
    }

    internal async Task ManageGoalAsync(ChatViewModel chat, GoalCommand? proposal = null)
    {
        if (chat.RunsLocalModel) throw new InvalidOperationException("Start a separate agent chat to pursue a goal.");
        if (chat.Remote)
        {
            await ShowActivityAsync();
            return;
        }
        if (chat.ApiManaged || chat.Removed || chat.IsGroup)
            throw new InvalidOperationException("Choose a private conversation to manage a goal.");
        var host = _host;
        var goal = chat.Goal = chat.Id == null ? null : host.CurrentGoal(chat.Id);
        if (chat.Busy || chat.Submitting || chat.WorkingElsewhere || chat.Archived || goal?.Status == GoalStatus.Running)
        {
            var running = goal?.Status == GoalStatus.Running;
            var progress = new Sheet("Chat goal", running ? "Pause goal" : null, 560, 390);
            progress.Form.Children.Add(Ui.Label(chat.GoalStatusLine, "signal"));
            progress.Form.Children.Add(Ui.Label(goal?.Objective ?? "Try again when the conversation is available."));
            foreach (var criterion in goal?.Criteria ?? [])
                progress.Form.Children.Add(Ui.Label("•  " + criterion));
            if (goal?.Contract != null) progress.Form.Children.Add(Ui.Label(goal.Contract.Describe()));
            if (running) progress.Form.Children.Add(Ui.Label("Pausing stops future turns. Check for actions that already took effect before resuming.", "muted"));
            if (await progress.OpenAsync(this, progress.Cancel, _lifetime.Token) && running && host == _host)
            {
                chat.Goal = host.PauseGoal(goal!.SessionId, goal.Revision);
                chat.Turn?.Cancel();
            }
            return;
        }

        var id = chat.Id;
        var draft = chat.Draft;
        var files = chat.Files.ToArray();
        var model = chat.Model;
        var workspace = chat.Workspace;
        bool replace = proposal != null && goal != null;
        var sheet = new Sheet(goal == null ? "Set a goal" : replace ? "Replace goal" : "Chat goal", "Save goal", 636, 642)
        {
            Height = double.NaN, SizeToContent = SizeToContent.Height
        };
        sheet.Form.Spacing = 12;
        if (goal != null)
        {
            var status = Ui.Label($"{chat.GoalStatusLine}  ·  {goal.TotalTurns} total", "signal");
            sheet.Form.Children.Add(status);
            if (replace)
            {
                sheet.Form.Children.Add(Ui.Label("Saving replaces the previous goal, criteria and contract.\n" + goal.Objective));
                if (goal.Contract != null) sheet.Form.Children.Add(Ui.Label(goal.Contract.Describe()));
            }
            else if (!string.IsNullOrEmpty(goal.Reason))
                sheet.Form.Children.Add(Ui.Label(goal.Reason + (goal.WaitSeconds is int seconds
                    ? $" Suggested wait of {seconds}s. Resume manually." : "")));
        }
        var objective = Ui.Input(proposal?.Text ?? goal?.Objective, "What should Hermes accomplish?", 3);
        objective.Name = "GoalObjective";
        objective.MaxLength = 4000;
        var budget = new NumericUpDown
        {
            Name = "GoalBudget", Minimum = 1, Maximum = 250, Increment = 1,
            Value = proposal?.Turns ?? (replace ? null : goal?.MaxTurns) ?? AgentHost.DefaultGoalTurns
        };
        sheet.Form.Children.Add(Ui.Field("Objective", objective));
        var entries = new List<TextBox>();
        var criteria = new StackPanel { Spacing = 8 };
        var add = new Button { Content = "Add criterion", Classes = { "outline" } };
        add.Click += (_, _) => AddCriterion("");
        var heading = Ui.Label("Success criteria", "section");
        heading.VerticalAlignment = VerticalAlignment.Center;
        sheet.Form.Children.Add(Ui.Columns(heading, add, "*,Auto"));
        sheet.Form.Children.Add(criteria);

        void AddCriterion(string value)
        {
            var item = Ui.Input(value, "One observable result", 2);
            item.MaxLength = 4000;
            entries.Add(item);
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(item);
            var remove = Ui.Button("Remove", (_, _) =>
            {
                criteria.Children.Remove(row);
                entries.Remove(item);
                add.IsEnabled = true;
            }, "flat");
            Grid.SetColumn(remove, 1);
            remove.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(remove);
            criteria.Children.Add(row);
            add.IsEnabled = entries.Count < 16;
            if (sheet.IsVisible) item.Focus();
        }

        if (!replace && goal != null)
            foreach (var criterion in goal.Criteria) AddCriterion(criterion);
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("Turn limit", budget),
            Ui.Label("Each turn can use tools and a separate model check. The provider may charge for both.", "muted"), "132,*"));
        sheet.Form.Children.Add(Ui.Label("Runs stay in this app. Closing it pauses the goal. Your draft and pending attachments stay separate.", "muted"));
        var readContract = AddGoalContractFields(sheet, proposal == null ? goal?.Contract : proposal.Contract);
        bool OriginalChat() => _current == chat && _host == host && id == chat.Id && chat.Draft == draft &&
            chat.Files.SequenceEqual(files) && chat.Model == model && chat.Workspace == workspace && !_closing;
        if (goal != null && !replace)
        {
            var clear = Ui.Button("Clear goal…", (_, _) => Run(async () =>
            {
                var confirm = new Sheet("Clear goal?", "Clear", 480, 275);
                confirm.Form.Children.Add(Ui.Label("Remove this goal, its criteria and any contract? Existing messages will remain in the chat."));
                if (goal.Contract != null) confirm.Form.Children.Add(Ui.Label(goal.Contract.Describe()));
                if (!await confirm.OpenAsync(sheet, confirm.Cancel, _lifetime.Token) || !sheet.IsVisible || !OriginalChat()) return;
                try
                {
                    host.ClearGoal(goal.SessionId, goal.Revision);
                    chat.Goal = null;
                    sheet.Close(false);
                }
                catch (Exception ex) { sheet.Fail(ex); }
            }), "flat");
            sheet.Form.Children.Add(clear);
        }

        bool run = false;
        SessionGoal? saved = null;
        async Task Save(bool start)
        {
            if (!OriginalChat() || chat.Busy || chat.Submitting || !chat.CanPost)
                throw new InvalidOperationException("The selected conversation changed.");
            string text = objective.Text?.Trim() ?? "";
            var items = entries.Select(item => item.Text?.Trim() ?? "").ToArray();
            if (budget.Value is not decimal limit || limit != decimal.Truncate(limit) || limit is < 1 or > 250)
                throw new ArgumentException("Choose a whole number from 1 to 250.");
            int turns = (int)limit;
            host.ValidateGoal(text, items);
            var contract = readContract();
            contract?.Validate();
            if (!replace && goal != null && text == goal.Objective && items.SequenceEqual(goal.Criteria) &&
                turns == goal.MaxTurns && contract == goal.Contract)
            {
                if (start && goal.Status == GoalStatus.Done)
                    throw new InvalidOperationException("Edit the completed goal to start a new round.");
                if (host.CurrentGoal(chat.Id!)?.Revision != goal.Revision)
                    throw new InvalidOperationException("The goal changed in another client. Reopen it before continuing.");
                saved = goal;
            }
            else if (contract != null || goal?.Contract != null)
            {
                bool SameEditor() => objective.Text?.Trim() == text && budget.Value == limit &&
                    entries.Select(item => item.Text?.Trim() ?? "").SequenceEqual(items) && readContract() == contract;
                var command = new GoalCommand(replace || goal == null ? GoalAction.Set : GoalAction.Edit, text, turns)
                {
                    Contract = contract
                };
                saved = await ReviewGoalAsync(chat, goal, command, items, sheet, SameEditor);
                id ??= chat.Id;
                if (saved == null)
                    throw new InvalidOperationException("Save not confirmed. Check the chat and its goal before trying again.");
            }
            else
            {
                if (chat.Id == null && !PrepareLocalChat(chat, AgentHost.TitleFrom(text)))
                    throw new InvalidOperationException(DraftChangedElsewhere);
                id = chat.Id;
                saved = host.SaveGoal(chat.Id!, goal?.Revision ?? 0, text, items, turns, replace);
            }
            chat.Goal = saved;
            run = start;
        }

        sheet.Save = () => Save(false);
        sheet.Accept.Classes.Remove("primary");
        sheet.Accept.Classes.Add("outline");
        var review = Ui.Button("Review & run", async (_, _) =>
        {
            try { await Save(true); if (sheet.IsVisible) sheet.Close(true); }
            catch (Exception ex) { sheet.Fail(ex); }
        }, "primary");
        sheet.Actions.Children.Add(review);
        if (!await sheet.OpenAsync(this, objective, _lifetime.Token)) return;
        await RefreshAsync();
        if (run && saved != null && OriginalChat()) await StartGoalAsync(chat, saved);
    }
}
