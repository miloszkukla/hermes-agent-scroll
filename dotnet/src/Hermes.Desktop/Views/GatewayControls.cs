using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Hermes.Desktop.ViewModels;
using Hermes.Gateway;
using static Hermes.Gateway.GatewayControlAction;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly HashSet<ChatViewModel> _changingControls = [];

    private async Task LoadRemoteControlsAsync(ChatViewModel chat)
    {
        if (_current != chat || _remoteCards is not { } target || _inspectorStop == null) return;
        target.Children.Clear();
        if (chat.Id is not { } id || _gateway is not { IsConnected: true } owner || chat.IsGroup) return;
        var token = _inspectorStop.Token;
        if (owner.SupportsSessionControls == false) return;
        target.Children.Add(Ui.Label("Loading session controls…", "muted"));
        try
        {
            var state = await owner.ReadControlAsync(id, token);
            if (!token.IsCancellationRequested && _remoteCards == target) DrawRemoteControls(owner, chat, state);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (GatewayRpcException ex) when (ex.Code == -32601) { target.Children.Clear(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_remoteCards != target || _current != chat || owner != _gateway || token.IsCancellationRequested) return;
            target.Children.Clear();
            target.Children.Add(Ui.Label(Ui.Error(ex), "error"));
            target.Children.Add(Ui.Button("Reload controls", (_, _) => Run(() => LoadRemoteControlsAsync(chat)), "outline"));
        }
    }

    private void DrawRemoteControls(GatewayClient owner, ChatViewModel chat, GatewayControlSnapshot state)
    {
        if (_remoteCards is not { } panel || _current != chat || owner != _gateway || chat.Id != state.SessionId ||
            !ReferenceEquals(state, owner.CurrentControl(state.SessionId))) return;
        panel.Children.Clear();
        if (state.IsEmpty) return;
        bool editable = owner.SupportsSessionControlActions != false;

        void Label(string? value, string? style = null)
        {
            if (!string.IsNullOrWhiteSpace(value)) panel.Children.Add(Ui.Label(value, style));
        }

        void Actions(params GatewayControlAction[] actions)
        {
            if (!editable) return;
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var action in actions.Where(state.Can))
            {
                var button = Ui.Button(ControlLabel(action), (_, _) => Run(() => ChangeRemoteControlAsync(owner, chat, state, action)), "outline");
                button.Margin = new(0, 0, 6, 6);
                row.Children.Add(button);
            }
            if (row.Children.Count > 0) panel.Children.Add(row);
        }

        if (state.Goal is { } goal)
        {
            Label("Goal", "section");
            Label($"{goal.DisplayStatus}  ·  {goal.TurnsUsed}/{goal.MaxTurns} turns", "signal");
            Label(goal.Title);
            var contract = goal.Contract;
            foreach (var (name, value) in new[] { ("Outcome", contract.Outcome), ("Verification", contract.Verification),
                ("Constraints", contract.Constraints), ("Boundaries", contract.Boundaries), ("Stop when", contract.StopWhen) })
                if (value.Length > 0) Label(name + "   " + value, "muted");
            Label(goal.WaitBarrier?.Reason ?? goal.PausedReason ?? goal.LastReason, "muted");
            if (goal.WaitBarrier is { } wait)
                Label(wait.Pid is int pid ? $"Waiting on process {pid}" : wait.SessionId is { } id
                    ? $"Waiting on session {id}" : "Waiting on the gateway", "muted");
            Actions(GoalPause, GoalResume, GoalUnwait, GoalEdit, GoalClear);
            for (int i = 0; i < goal.Subgoals.Count; i++)
            {
                var index = i + 1;
                var text = Ui.Label($"{index}. {goal.Subgoals[i]}");
                if (editable && state.Can(SubgoalRemove))
                    panel.Children.Add(Ui.Columns(text, Ui.Button("Remove", (_, _) => Run(() =>
                        ChangeRemoteControlAsync(owner, chat, state, SubgoalRemove, index: index)), "compact"), "*,Auto"));
                else panel.Children.Add(text);
            }
            Actions(SubgoalAdd, SubgoalClear);
            if (goal.Gates.Count > 0) Label("Checks run by the gateway", "section");
            foreach (var gate in goal.Gates)
                Label($"{gate.Command}\nAttempts   {gate.Attempts}   ·   Last exit   {gate.LastExitCode?.ToString() ?? "—"}", "muted");
            panel.Children.Add(new Separator());
        }
        if (state.Loop is { } loop)
        {
            Label("Loop", "section");
            Label(loop.DisplayStatus + "  ·  " + loop.Cadence, "signal");
            Label(loop.Prompt);
            if (loop.Until.Length > 0) Label("Until   " + loop.Until, "muted");
            Label($"{loop.TicksFired} checks so far", "muted");
            Label(loop.PausedReason ?? loop.LastStopReason, "muted");
            Actions(LoopPause, LoopResume, LoopStop);
            panel.Children.Add(new Separator());
        }
        if (state.Heartbeat is { } heartbeat)
        {
            Label("Heartbeat", "section");
            Label(heartbeat.DisplayStatus + "  ·  " + heartbeat.Cadence, "signal");
            Label(heartbeat.Prompt);
            Label($"{heartbeat.FireCount} checks so far", "muted");
            Actions(HeartbeatPause, HeartbeatResume, HeartbeatClear);
            panel.Children.Add(new Separator());
        }
        if (!editable) Label("This gateway exposes read-only controls.", "muted");
        panel.Children.Add(Ui.Button("Refresh controls", (_, _) => Run(() => LoadRemoteControlsAsync(chat)), "flat"));
    }

    private static string ControlLabel(GatewayControlAction action) => action switch
    {
        GoalEdit => "Edit goal", GoalPause => "Pause goal", GoalResume => "Resume goal",
        GoalClear => "Clear goal", GoalUnwait => "End wait", SubgoalAdd => "Add criterion",
        SubgoalRemove => "Remove criterion", SubgoalClear => "Clear criteria",
        LoopPause => "Pause loop", LoopResume => "Resume loop", LoopStop => "Stop loop",
        HeartbeatPause => "Pause heartbeat", HeartbeatResume => "Resume heartbeat", HeartbeatClear => "Clear heartbeat",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private async Task ChangeRemoteControlAsync(GatewayClient owner, ChatViewModel chat, GatewayControlSnapshot state,
        GatewayControlAction action, string? text = null, int? index = null)
    {
        bool Selected() => !_closing && _current == chat && _gateway == owner && owner.IsConnected && chat.Id == state.SessionId;
        if (!Selected() || !_changingControls.Add(chat)) return;
        try
        {
            if (!state.Can(action)) throw new InvalidOperationException("This action is unavailable. Check Chat activity.");
            if (action == GoalResume && (chat.Busy || chat.Submitting || chat.QueueHeld || chat.Pending.Count > 0 ||
                _submissions.ContainsKey(state.SessionId)))
                throw new InvalidOperationException("Resolve any pending or unconfirmed turns before resuming the goal.");
            string label = ControlLabel(action);
            string? detail = action switch
            {
                LoopPause or LoopResume or LoopStop => state.Loop?.Prompt,
                HeartbeatPause or HeartbeatResume or HeartbeatClear => state.Heartbeat?.Prompt,
                SubgoalRemove when index is > 0 && index <= state.Goal?.Subgoals.Count => state.Goal.Subgoals[index.Value - 1],
                _ => state.Goal?.Title
            };
            var review = new Sheet(label + "?", label, 560, 390);
            review.Form.Children.Add(Ui.Label("Connected gateway  ·  " + chat.Title, "signal"));
            review.Form.Children.Add(Ui.Label(detail ?? ""));
            if (action is GoalEdit or SubgoalAdd)
            {
                var editor = Ui.Input(text ?? (action == GoalEdit ? state.Goal?.Title : null), "Text to save", 3);
                review.Form.Children.Add(Ui.Field(action == GoalEdit ? "New objective" : "Success criterion", editor));
                review.Save = () =>
                {
                    if (string.IsNullOrWhiteSpace(editor.Text)) throw new ArgumentException("Enter nonempty text.");
                    text = editor.Text.Trim();
                    return Task.CompletedTask;
                };
            }
            bool mayRun = action is GoalResume or GoalUnwait or LoopResume or HeartbeatResume or GoalEdit or SubgoalAdd or SubgoalRemove or SubgoalClear;
            review.Form.Children.Add(Ui.Label(mayRun
                ? "This changes the shared session. The gateway may continue working and incur charges under its own permissions."
                : "This changes the shared session for all connected clients.", "muted"));
            if (!await review.OpenAsync(this, review.Cancel, _lifetime.Token) || !Selected()) return;
            var result = await owner.ApplyControlAsync(state, action, text, index, _lifetime.Token);
            if (!Selected()) return;
            DrawRemoteControls(owner, chat, result.Control);
            if (result.Dispatch.Type != "send") return;
            if (action != GoalResume || !owner.CanSubmitGoalResume(result))
            {
                chat.Warning = "The gateway updated this chat. No follow-up was sent. Check the latest activity.";
                return;
            }
            await ReviewGatewayContinuationAsync(owner, chat, result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Selected())
            {
                chat.Warning = ex is GatewayRpcException { Code: -32601 }
                    ? "The gateway does not support these controls." : Ui.Error(ex);
                await LoadRemoteControlsAsync(chat);
            }
        }
        finally { _changingControls.Remove(chat); }
    }

    private async Task ReviewGatewayContinuationAsync(GatewayClient owner, ChatViewModel chat, GatewayControlResult result)
    {
        var review = new Sheet("Send continuation?", "Send once", 610, 490);
        review.Form.Children.Add(Ui.Label($"Connected gateway  ·  {chat.Title}", "signal"));
        review.Form.Children.Add(Ui.Label("The gateway marked this goal active. Sending this prompt can start agent turns and separate model evaluations under the gateway’s budget. Your draft and attachments stay separate."));
        review.Form.Children.Add(new SelectableTextBlock { Text = result.Dispatch.Message, TextWrapping = TextWrapping.Wrap });
        if (!await review.OpenAsync(this, review.Cancel, _lifetime.Token))
        {
            chat.Warning = "The goal is active on the gateway. No follow-up was sent by this window.";
            return;
        }
        if (_closing || _current != chat || _gateway != owner || chat.Id != result.Control.SessionId || chat.Busy ||
            chat.Submitting || chat.QueueHeld || chat.Pending.Count > 0 || _submissions.ContainsKey(result.Control.SessionId) ||
            !owner.CanSubmitGoalResume(result))
            throw new InvalidOperationException("The selected conversation changed. No follow-up was sent.");
        chat.Submitting = true;
        try
        {
            var receipt = await owner.SubmitGoalResumeAsync(result, _lifetime.Token);
            if (_gateway != owner) return;
            if (receipt.Status is "unknown" or "failed" or "rejected" || receipt.Outcome is "unknown" or "failed")
                chat.Warning = "Could not confirm the continuation. Check the transcript before proceeding.";
            else if (receipt.Status == "terminal")
            {
                await MountChatAsync(owner, receipt.SessionId);
            }
        }
        finally { chat.Submitting = false; }
    }

    private async Task RemoteAutomationAsync(ChatViewModel chat, string command, string? argument, string full)
    {
        if (chat.IsGroup) throw new InvalidOperationException("Select a single connected chat.");
        var owner = _gateway ?? throw new InvalidOperationException("Connect to Hermes first.");
        var parts = (argument ?? "").Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string verb = parts.FirstOrDefault()?.ToLowerInvariant() ?? "";
        string? value = parts.ElementAtOrDefault(1);
        if (command == "/controls" || verb is "" or "status" or "list" or "show" or "subgoals")
        {
            if (_remoteCards != null) await LoadRemoteControlsAsync(chat);
            else await ShowActivityAsync();
            if (chat.Id == null) chat.Warning = "Start a connected conversation to view its controls.";
            else if (owner.SupportsSessionControls == false) chat.Warning = "The gateway does not expose session controls.";
            return;
        }
        GatewayControlAction? action = (command, verb) switch
        {
            ("/goal", "pause") => GoalPause,
            ("/goal", "resume" or "continue" or "unpause") => GoalResume,
            ("/goal", "clear" or "cancel" or "done" or "stop") => GoalClear,
            ("/goal", "unwait") => GoalUnwait,
            ("/goal", "edit") => GoalEdit,
            ("/subgoal" or "/goal", "add") => SubgoalAdd,
            ("/subgoal" or "/goal", "remove") when value == "all" => SubgoalClear,
            ("/subgoal", "clear") => SubgoalClear,
            ("/subgoal" or "/goal", "remove") => SubgoalRemove,
            ("/loop", "pause") => LoopPause, ("/loop", "resume") => LoopResume, ("/loop", "stop" or "clear") => LoopStop,
            ("/heartbeat", "pause") => HeartbeatPause, ("/heartbeat", "resume") => HeartbeatResume,
            ("/heartbeat", "clear") => HeartbeatClear,
            _ => null
        };
        if (action == null)
        {
            if (await ConfirmAsync("Run on the gateway?", full + "\n\nThis may schedule work or call a model on the connected agent.", "Run command"))
                await GatewayCommandAsync(full);
            return;
        }
        int? index = null;
        if (action == SubgoalRemove)
        {
            if (!int.TryParse(value, out var number) || number < 1)
                throw new ArgumentException("Supply the criterion number to remove.");
            index = number;
            value = null;
        }
        if (action == SubgoalClear && value == "all") value = null;
        if (action is not (GoalEdit or SubgoalAdd) && value != null)
            throw new ArgumentException("Use the session controls in Chat activity for this command.");
        if (chat.Id == null) throw new InvalidOperationException("Open a connected chat first.");
        var state = await owner.ReadControlAsync(chat.Id, _lifetime.Token);
        await ChangeRemoteControlAsync(owner, chat, state, action.Value, value, index);
    }
}
