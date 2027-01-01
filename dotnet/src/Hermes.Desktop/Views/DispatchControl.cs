using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hermes.Application;
using Hermes.Desktop.ViewModels;

namespace Hermes.Desktop.Views;

public sealed partial class MainWindow
{
    private const string HeldDraft = "New work is paused. Your draft is still here. Select Paused below to review.";
    private bool _pauseVisible;

    private void ManageDispatch(object? sender, RoutedEventArgs e) => Run(ManageDispatchAsync);

    private void ShowDispatchState(bool paused)
    {
        PauseIndicator.IsVisible = !_current.Remote;
        if (_current.Remote) return;
        if (paused)
        {
            foreach (var chat in _open.Values)
            {
                if (chat.Remote || chat.QueuePermit == null) continue;
                chat.QueuePermit = null;
                UpdateLocalQueueLabel(chat);
            }
        }
        else if (_pauseVisible)
        {
            foreach (var chat in _open.Values)
                if (chat.Warning == HeldDraft) chat.Warning = null;
            if (_current.Warning == HeldDraft) _current.Warning = null;
        }
        if (_pauseVisible == paused) return;
        _pauseVisible = paused;
        PauseLabel.IsVisible = paused;
        PauseIndicator.Classes.Set("selected", paused);
        string hint = paused ? "New work is paused. Manage local pauses" : "Pause new work on this device";
        ToolTip.SetTip(PauseIndicator, hint);
        AutomationProperties.SetName(PauseIndicator, hint);
    }

    private bool HoldNewWork(ChatViewModel chat)
    {
        bool held = _host.Pause.IsPaused;
        ShowDispatchState(held);
        if (held) chat.Warning = HeldDraft;
        return held;
    }

    private bool CanManageProfile(ChatViewModel chat, AgentHost host) =>
        !_closing && !_checkingClose && _host == host && _current == chat && _gateway == null &&
        chat.HasComposer && !chat.Busy && !chat.Remote && !chat.IsGroup && !chat.RunsLocalModel && chat.CanPost &&
        _live?.Chat != chat;

    internal static bool IsOperatorCommand(string text)
    {
        if (LiveReplyShare.ContainsInvitation(text)) return true;
        var line = text.AsSpan().Trim();
        if (line.Length < 2 || line[0] != '/') return false;
        if (IsSavedGoalControl(text)) return true;
        if (Matches(line, "/browser") || Matches(line, "/codex")) return true;
        if (FileRecoveryCommand.Matches(line)) return true;
        return Matches(line, "/busy") || Matches(line, "/pause") || Matches(line, "/agents") || Matches(line, "/tasks") ||
            Matches(line, "/btw") || Matches(line, "/diff") || Matches(line, "/plan") || Matches(line, "/init") ||
            BackgroundDraft(line) || ComposeCommand(line) || Matches(line, "/save") || SessionCommand(line) ||
            WriteControl(line) || TemplateControl(line) || BundleControl(line) || Matches(line, "/curator") ||
            Matches(line, "/autoprune") || Matches(line, "/moa") || Matches(line, "/worktree") ||
            Matches(line, "/discard") || Matches(line, "/live") || Matches(line, "/fast") || ModelControl(line) || TransferControl(line) ||
            ToolControlCommand.Matches(line) || NavigationCommand(line) || ClipboardCommand(line) || ProfileControl(line) || ImageCommand.Matches(line) || QueueCommand.IsCommand(text);
    }

    private static bool Matches(ReadOnlySpan<char> line, string name) =>
        line.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
        (line.Length == name.Length || char.IsWhiteSpace(line[name.Length]));

    private static bool BackgroundDraft(ReadOnlySpan<char> line) =>
        Matches(line, "/bg") || Matches(line, "/background") || Matches(line, "/review");

    private static bool SideDraft(string draft) =>
        IsSavedGoalControl(draft) ||
        Matches(draft.AsSpan().TrimStart(), "/codex") ||
        FileRecoveryCommand.Matches(draft) ||
        Matches(draft.AsSpan().TrimStart(), "/browser") ||
        Matches(draft.AsSpan().TrimStart(), "/busy") ||
        Matches(draft.AsSpan().TrimStart(), "/btw") || BackgroundDraft(draft.AsSpan().TrimStart()) ||
        ComposeCommand(draft.AsSpan().TrimStart()) || Matches(draft.AsSpan().TrimStart(), "/save") ||
        SessionCommand(draft.AsSpan().TrimStart()) || WriteControl(draft.AsSpan().TrimStart()) ||
        TemplateControl(draft.AsSpan().TrimStart()) || BundleControl(draft.AsSpan().TrimStart()) ||
        Matches(draft.AsSpan().TrimStart(), "/curator") || Matches(draft.AsSpan().TrimStart(), "/autoprune") ||
        Matches(draft.AsSpan().TrimStart(), "/moa") || Matches(draft.AsSpan().TrimStart(), "/worktree") ||
        Matches(draft.AsSpan().TrimStart(), "/discard") || Matches(draft.AsSpan().TrimStart(), "/fast") ||
        ModelControl(draft.AsSpan().TrimStart()) ||
        ImageCommand.Matches(draft) || ClipboardCommand(draft.AsSpan().TrimStart()) || NavigationCommand(draft.AsSpan().TrimStart()) || TransferControl(draft.AsSpan().TrimStart()) ||
        ToolControlCommand.Matches(draft) || ProfileControl(draft.AsSpan().TrimStart()) || LiveCommand(draft) || LiveReplyShare.ContainsInvitation(draft);

    private Task OperatorCommandAsync(ChatViewModel chat)
    {
        string text = chat.Draft.Trim();
        if (chat.BusyDraft && !chat.Busy)
        {
            chat.Warning = "That reply has ended. Clear the held draft and type the command again.";
            return Task.CompletedTask;
        }
        if (LiveReplyShare.ContainsInvitation(text))
        {
            chat.Warning = LiveInputHint;
            return Task.CompletedTask;
        }
        if (IsSavedGoalControl(text)) return GoalContractCommandAsync(chat);
        if (Matches(text, "/codex")) return CodexCommandAsync(chat, text);
        if (Matches(text, "/browser")) return BrowserAsync(chat, chat.Draft);
        if (chat.HasBrowser && !ReaderControl(text))
        {
            chat.Warning = ReaderOnly;
            return Task.CompletedTask;
        }
        if (Matches(text, "/busy")) return BusyCommandAsync(chat, text);
        if (LiveCommand(text)) return LiveControlAsync(chat, chat.Draft);
        if (LiveBlocksCommands(chat)) return Task.CompletedTask;
        if (Matches(text, "/fast")) return FastAsync(chat, chat.Draft);
        if (ModelControl(text)) return SessionModelAsync(chat, chat.Draft);
        if (ClipboardCommand(text)) return ClipboardAsync(chat, chat.Draft);
        if (ProfileControl(text)) return ProfileControlAsync(chat, chat.Draft, fromDraft: true);
        if (ImageCommand.Matches(text)) return StageImageAsync(chat);
        if (ToolControlCommand.Matches(text)) return ToolControlsAsync(chat);
        if (FileRecoveryCommand.Matches(text)) return FileRecoveryAsync(chat, draft: chat.Draft);
        if (TransferControl(text)) return TransferAsync(chat, chat.Draft);
        if (Matches(text, "/discard")) return ReviewDiscardAsync(chat, chat.Draft);
        if (NavigationCommand(text)) return NavigationAsync(chat, text);
        if (Matches(text, "/autoprune")) return RetentionAsync(chat, chat.Draft);
        if (Matches(text, "/moa")) return MixtureAsync(chat, chat.Draft);
        if (Matches(text, "/worktree")) return WorktreeAsync(chat, chat.Draft);
        if (Matches(text, "/curator")) return CuratorAsync(chat, chat.Draft);
        if (BundleControl(text)) return BrowseBundlesAsync(chat, chat.Draft);
        if (TemplateControl(text)) return TemplateControlAsync(chat, chat.Draft);
        if (WriteControl(text)) return WriteControlAsync(chat, chat.Draft);
        if (SessionCommand(text)) return SessionCommandAsync(chat, text, chat.Draft);
        if (ComposeCommand(text)) return ComposeAsync(chat, true);
        if (Matches(text, "/save")) return SaveTranscriptAsync(chat, chat.Draft);
        if (text.StartsWith("/pause", StringComparison.OrdinalIgnoreCase)) return DispatchCommandAsync(chat, text);
        if (BackgroundDraft(text)) return BackgroundCommandAsync(chat, chat.Draft);
        if (SideDraft(text)) return OpenSideQuestionAsync(chat, chat.Draft);
        if (Matches(text, "/diff")) return DiffCommandAsync(chat, text);
        if (Matches(text, "/plan") || Matches(text, "/init")) return ProjectCommandAsync(chat, chat.Draft);
        if (QueueCommand.IsCommand(text)) return RunQueueCommandAsync(chat, chat.Draft);
        if (text.Any(char.IsWhiteSpace))
        {
            chat.Warning = "Use /agents to choose a subagent before sending instructions.";
            return Task.CompletedTask;
        }
        chat.Draft = "";
        return ShowWorkersAsync();
    }

    private async Task DispatchCommandAsync(ChatViewModel chat, string text)
    {
        if (chat.Remote)
        {
            chat.Warning = "Only the operator on the gateway can manage its pause. This command stayed on your device.";
            return;
        }
        var argument = text[6..].Trim();
        if (argument.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            if (chat.Draft.Trim() == text) chat.Draft = "";
            await ManageDispatchAsync();
            return;
        }
        bool resume = argument.ToLowerInvariant() is "off" or "resume" or "stop" or "disengage";
        var pause = _host.Pause;
        if (resume) pause.Resume();
        else pause.Engage(argument);
        if (chat.Draft.Trim() == text) chat.Draft = "";
        var state = pause.Read();
        ShowDispatchState(state.IsPaused);
        if (resume && state.GlobalPaused)
            chat.Warning = "All local agents are paused. Select Paused below to review the wider pause.";
    }

    internal async Task ManageDispatchAsync()
    {
        if (_gateway != null) throw new InvalidOperationException("Return to this device to manage its local agents.");
        var host = _host;
        var pause = host.Pause;
        var profile = pause.ReadScope(global: false);
        var all = pause.ReadScope(global: true);
        var sheet = new Sheet("Pause and resume work", "Pause agent", 570, 475);
        var scope = new ComboBox
        {
            ItemsSource = new[] { "This agent  ·  " + host.Profile.Name, "All agents in this Hermes home" },
            SelectedIndex = all.IsPaused && !profile.IsPaused ? 1 : 0
        };
        bool Global() => scope.SelectedIndex == 1;
        PauseState Selected() => Global() ? all : profile;
        var state = Ui.Label("", "section");
        var detail = Ui.Label("");
        var reason = Ui.Input(placeholder: "Optional reason");
        var entry = Ui.Field("Local note", reason, "Saved on this device. Leave out passwords and keys.");
        var consequence = Ui.Label("", "muted");
        sheet.Form.Children.Add(Ui.Field("Scope", scope));
        sheet.Form.Children.Add(state);
        sheet.Form.Children.Add(detail);
        sheet.Form.Children.Add(entry);
        sheet.Form.Children.Add(consequence);
        scope.SelectionChanged += (_, _) => Display();
        Display();
        sheet.Save = () =>
        {
            bool global = Global();
            if (host != _host || _gateway != null || scope.SelectedIndex < 0 ||
                profile != pause.ReadScope(global: false) || all != pause.ReadScope(global: true))
                throw new InvalidOperationException("The pause changed elsewhere. Reopen this panel to review it.");
            if (Selected().IsPaused) pause.Resume(global);
            else pause.Engage(reason.Text, global);
            ShowDispatchState(pause.IsPaused);
            return Task.CompletedTask;
        };
        await sheet.OpenAsync(this, sheet.Cancel, _lifetime.Token);

        void Display()
        {
            var selected = Selected();
            bool global = Global();
            state.Text = selected.IsPaused
                ? selected.EngagedAt is { } time ? $"Paused  ·  {time.ToLocalTime():g}" : "Paused"
                : !global && all.IsPaused ? "Held by the pause on all agents" : "Accepting new work";
            detail.Text = selected.IsPaused ? selected.Reason ?? "No local note." :
                "New messages and scheduled runs will be blocked. Active turns can finish. You can still read history and answer approval requests.";
            entry.IsVisible = !selected.IsPaused;
            consequence.Text = selected.IsPaused ?
                (global && profile.IsPaused ? $"The separate pause on {host.Profile.Name} will stay in place. " :
                    !global && all.IsPaused ? "The pause on all agents will stay in place. " : "") +
                "Due routines can run again once all pauses are lifted. Held queues, goals and loops need separate review." :
                "The pause stays in effect after restarting Hermes. Connected gateways have their own controls.";
            sheet.Accept.Content = selected.IsPaused ? global ? "Resume all" : "Resume agent" :
                global ? "Pause all" : "Pause agent";
        }
    }
}
