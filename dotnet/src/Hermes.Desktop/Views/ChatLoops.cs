using Avalonia.Controls;
using Hermes.Application;
using Hermes.Desktop.ViewModels;
using Hermes.Storage;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task LoopCommandAsync(ChatViewModel chat, string? value)
    {
        var command = LoopCommand.Parse(value ?? "");
        if (command.Action == LoopAction.Help)
        {
            await ShowTextAsync("Recurring checks", LoopCommand.Help);
            return;
        }
        if (command.Action is LoopAction.Show or LoopAction.Start)
        {
            await ManageLoopAsync(chat, command.Action == LoopAction.Start ? command : null);
            return;
        }
        var host = _host;
        if (chat.Id == null || host.CurrentLoop(chat.Id) is not { } loop)
            throw new InvalidOperationException("Set a loop first with /loop [INTERVAL] TASK.");
        switch (command.Action)
        {
            case LoopAction.Pause:
            case LoopAction.Stop when loop.Status == LoopStatus.Running:
                chat.Loop = host.PauseLoop(loop.SessionId, loop.Revision);
                break;
            case LoopAction.Stop:
                if (!await ConfirmAsync("Remove this loop?", loop.Prompt, "Remove") || host != _host) return;
                host.ClearLoop(loop.SessionId, loop.Revision);
                chat.Loop = null;
                break;
            case LoopAction.Resume:
                if (await CanStartAutomationAsync(chat, loop.SessionId))
                    await RunLocalTurnsAsync(chat, loop: loop);
                break;
        }
    }

    private static string IntervalLabel(int? seconds) => seconds switch
    {
        null => "",
        int n when n % 3600 == 0 => $"{n / 3600}h",
        int n when n % 60 == 0 => $"{n / 60}m",
        int n => $"{n}s"
    };

    internal async Task ManageLoopAsync(ChatViewModel chat, LoopCommand? proposal = null)
    {
        if (chat.RunsLocalModel) throw new InvalidOperationException("Start a separate agent chat for recurring checks.");
        if (chat.Remote)
        {
            await ShowActivityAsync();
            return;
        }
        if (chat.ApiManaged || chat.Removed || chat.IsGroup)
            throw new InvalidOperationException("Choose a private conversation for recurring checks.");
        var host = _host;
        var loop = chat.Loop = chat.Id == null ? null : host.CurrentLoop(chat.Id);
        if (chat.Busy || chat.Submitting || chat.WorkingElsewhere || chat.Archived || loop?.Status == LoopStatus.Running)
        {
            bool running = loop?.Status == LoopStatus.Running;
            var progress = new Sheet("Recurring checks", running ? "Pause loop" : null, 560, 390);
            if (loop != null)
            {
                progress.Form.Children.Add(Ui.Label(chat.LoopStatusLine, "signal"));
                progress.Form.Children.Add(Ui.Label(loop.Prompt));
                if (loop.Until != null) progress.Form.Children.Add(Ui.Label("Stop condition\n" + loop.Until));
                progress.Form.Children.Add(Ui.Label(AgentHost.LoopCadence(loop), "section"));
                if (loop.NextDueAt is { } due)
                    progress.Form.Children.Add(Ui.Label($"Next check   {due.LocalDateTime:yyyy-MM-dd HH:mm:ss}", "muted"));
            }
            else progress.Form.Children.Add(Ui.Label("Try again when the conversation is available."));
            if (await progress.OpenAsync(this, progress.Cancel, _lifetime.Token) && running && _host == host)
            {
                chat.Loop = host.PauseLoop(loop!.SessionId, loop.Revision);
                chat.Turn?.Cancel();
            }
            return;
        }

        var sheet = new Sheet("Recurring checks", "Save loop", 634, 600)
        {
            Height = double.NaN, SizeToContent = SizeToContent.Height
        };
        sheet.Form.Spacing = 12;
        if (loop != null)
        {
            sheet.Form.Children.Add(Ui.Label(chat.LoopStatusLine, "signal"));
            if (proposal != null)
                sheet.Form.Children.Add(Ui.Label("Saving replaces the previous schedule.\n" + loop.Prompt));
            else if (!string.IsNullOrEmpty(loop.Reason))
                sheet.Form.Children.Add(Ui.Label(loop.Reason));
        }
        var prompt = Ui.Input(proposal?.Prompt ?? loop?.Prompt, "What should Hermes check?", 3);
        prompt.Name = "LoopPrompt";
        prompt.MaxLength = 4000;
        var interval = Ui.Input(IntervalLabel(proposal != null ? proposal.IntervalSeconds : loop?.IntervalSeconds), "Self-paced");
        interval.Name = "LoopInterval";
        var times = new NumericUpDown
        {
            Minimum = 1, Maximum = 100, Increment = 1, Name = "LoopTimes",
            Value = proposal?.Times ?? loop?.MaxTicks ?? LoopCommand.DefaultTimes
        };
        var later = new CheckBox { Content = "Wait one interval before the first check", IsChecked = proposal?.Later ?? loop?.Later ?? false };
        var until = Ui.Input(proposal != null ? proposal.Until : loop?.Until, "For example, the build log reports success", 2);
        until.Name = "LoopUntil";
        until.MaxLength = 4000;
        sheet.Form.Children.Add(Ui.Field("Task", prompt));
        sheet.Form.Children.Add(Ui.Columns(Ui.Field("Interval", interval), Ui.Field("Maximum checks", times)));
        sheet.Form.Children.Add(Ui.Label("Use 30s to 1d, such as 5m or 1h30m. Leave blank for self-paced checks that slow down when replies repeat.", "muted"));
        sheet.Form.Children.Add(later);
        sheet.Form.Children.Add(Ui.Field("Stop condition  ·  optional", until,
            "A condition adds a separate model request to evaluate each reply. Provider charges can apply."));
        sheet.Form.Children.Add(Ui.Label("Keep this app open. Pause the loop before sending another message.", "muted"));

        bool finished = loop != null && (loop.Status is LoopStatus.Done or LoopStatus.Exhausted || loop.TicksUsed == loop.MaxTicks);
        var renew = new CheckBox { Content = "Start a new schedule with a fresh budget" };
        if (loop != null && proposal == null)
        {
            if (finished) sheet.Form.Children.Add(renew);
            else sheet.Form.Children.Add(Ui.Label("Changing the task or timing resets the check count.", "muted"));
            sheet.Form.Children.Add(Ui.Button("Remove loop…", (_, _) => Run(async () =>
            {
                var confirm = new Sheet("Remove this loop?", "Remove", 480, 275);
                confirm.Form.Children.Add(Ui.Label("Existing messages will remain in the chat."));
                if (!await confirm.OpenAsync(sheet, confirm.Cancel, _lifetime.Token) || !sheet.IsVisible || host != _host) return;
                try
                {
                    host.ClearLoop(loop.SessionId, loop.Revision);
                    chat.Loop = null;
                    sheet.Close(false);
                }
                catch (Exception ex) { sheet.Fail(ex); }
            }), "flat"));
        }

        bool run = false;
        SessionLoop? saved = null;
        void Save(bool start)
        {
            if (host != _host || _current != chat || chat.Submitting || !chat.CanPost || chat.Busy || _closing)
                throw new InvalidOperationException("The selected conversation changed.");
            string text = prompt.Text?.Trim() ?? "";
            string? condition = string.IsNullOrWhiteSpace(until.Text) ? null : until.Text.Trim();
            host.ValidateGoal(text, condition == null ? [] : [condition]);
            string period = interval.Text?.Trim() ?? "";
            int? seconds = null;
            if (period.Length > 0)
            {
                if (period.Any(char.IsWhiteSpace)) throw new ArgumentException("Enter an interval such as 30s, 5m or 1h30m.");
                seconds = LoopCommand.Parse(period + " check").IntervalSeconds ??
                    throw new ArgumentException("Enter an interval such as 30s, 5m or 1h30m.");
            }
            if (times.Value is not decimal count || count != decimal.Truncate(count) || count is < 1 or > 100)
                throw new ArgumentException("Choose a whole number from 1 to 100.");
            var command = new LoopCommand(LoopAction.Start, text, seconds, (int)count, later.IsChecked == true, condition);
            if (chat.Id == null && !PrepareLocalChat(chat, AgentHost.TitleFrom(text)))
                throw new InvalidOperationException(DraftChangedElsewhere);
            if (loop != null && proposal == null && renew.IsChecked != true && loop.Prompt == text &&
                loop.IntervalSeconds == seconds && loop.MaxTicks == (int)count && loop.Later == command.Later && loop.Until == condition)
            {
                if (start && finished) throw new InvalidOperationException("Choose a fresh budget before starting again.");
                if (host.CurrentLoop(chat.Id!)?.Revision != loop.Revision)
                    throw new InvalidOperationException("The loop changed in another client. Reopen it before continuing.");
                saved = loop;
            }
            else saved = host.SaveLoop(chat.Id!, loop?.Revision ?? 0, command);
            chat.Loop = saved;
            run = start;
        }

        sheet.Save = () => { Save(false); return Task.CompletedTask; };
        sheet.Accept.Classes.Remove("primary");
        sheet.Accept.Classes.Add("outline");
        sheet.Actions.Children.Add(Ui.Button("Review & run", (_, _) =>
        {
            try { Save(true); sheet.Close(true); }
            catch (Exception ex) { sheet.Fail(ex); }
        }, "primary"));
        if (!await sheet.OpenAsync(this, prompt, _lifetime.Token)) return;
        await RefreshAsync();
        if (run && saved != null && host == _host && await CanStartAutomationAsync(chat, saved.SessionId))
            await RunLocalTurnsAsync(chat, loop: saved);
    }
}
