using Hermes.Application;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static string LoopText(SessionLoop? loop)
    {
        if (loop == null) return "No loop set. Use /loop [INTERVAL] TASK to start one.";
        string text = $"{loop.Status}  ·  {AgentHost.LoopCadence(loop)}  ·  {loop.TicksUsed}/{loop.MaxTicks} checks\n{loop.Prompt}";
        if (loop.Until != null) text += "\nStop condition   " + loop.Until;
        if (loop.NextDueAt is { } due) text += $"\nNext check   {due.LocalDateTime:yyyy-MM-dd HH:mm:ss}";
        if (loop.Reason != null) text += "\n" + loop.Reason;
        return text;
    }

    private int SessionLoopCommand(string id, string operation)
    {
        var loop = _host.CurrentLoop(id);
        switch (operation)
        {
            case "": case "status": case "show": break;
            case "pause" when loop != null:
                loop = _host.PauseLoop(id, loop.Revision);
                break;
            case "pause": throw new InvalidOperationException("No loop set.");
            default: throw new ArgumentException("Use sessions loop ID [pause]. Set, stop and resume loops in an interactive chat.");
        }
        return Print(new { sessionId = id, loop }, LoopText(loop));
    }

    private async Task LoopAsync(Conversation chat, string argument, CancellationToken token)
    {
        var command = LoopCommand.Parse(argument);
        var loop = chat.Session == null ? null : _host.CurrentLoop(chat.Session.Id);
        switch (command.Action)
        {
            case LoopAction.Help: output.WriteLine(LoopCommand.Help); return;
            case LoopAction.Show: output.WriteLine(Clean(LoopText(loop))); return;
            case LoopAction.Pause when loop != null:
                output.WriteLine(Clean(LoopText(_host.PauseLoop(loop.SessionId, loop.Revision))));
                return;
            case LoopAction.Stop when loop != null:
                if (loop.Status == LoopStatus.Running)
                {
                    output.WriteLine(Clean(LoopText(_host.PauseLoop(loop.SessionId, loop.Revision))));
                    return;
                }
                if (!await ConfirmOnceAsync($"Remove recurring checks for this chat?\n{LoopText(loop)}", token)) return;
                _host.ClearLoop(loop.SessionId, loop.Revision);
                output.WriteLine("Loop cleared.");
                return;
        }
        if (command.Action != LoopAction.Start && loop == null)
            throw new InvalidOperationException("Set a loop first with /loop [INTERVAL] TASK.");
        _host.Pause.EnsureRunning();
        if (!CanAsk) throw new InvalidOperationException("Use an interactive terminal to review this loop first.");
        if (chat.Files.Count > 0 || !string.IsNullOrEmpty(chat.Skill))
            throw new InvalidOperationException("Send or detach pending files and skills before running a loop.");
        if (chat.Session != null && chat.Model != null &&
            chat.Model != (_host.Store.Get(chat.Session.Id)?.Model ?? _host.Settings.Model))
            throw new InvalidOperationException("Use /model ID to select the model for this conversation before running a loop.");
        if (command.Action == LoopAction.Start)
        {
            if (loop != null && !await ConfirmOnceAsync("Replace the current loop?\n" + LoopText(loop), token)) return;
            _host.ValidateGoal(command.Prompt, command.Until == null ? [] : [command.Until]);
            chat.Session ??= _host.CreateChat(_args.Get("name") ?? AgentHost.TitleFrom(command.Prompt), chat.Workspace, chat.Model);
            loop = _host.SaveLoop(chat.Session.Id, loop?.Revision ?? 0, command);
        }
        string id = loop!.SessionId;
        string model = _host.Store.Get(id)?.Model ?? _host.Settings.Model;
        await RunTurnAsync(id, model, async (callbacks, ct) =>
        {
            var result = await _host.RunLoopAsync(id, loop.Revision, callbacks with { Personality = chat.Personality },
                ct, p =>
                {
                    string label = p.Phase switch
                    {
                        LoopPhase.Waiting => $"Next check at {p.Loop.NextDueAt?.LocalDateTime:yyyy-MM-dd HH:mm:ss}. Ctrl+C to pause.",
                        LoopPhase.Acting => $"Check {p.Loop.TicksUsed}/{p.Loop.MaxTicks}",
                        LoopPhase.Checking => "Evaluating stop condition…",
                        _ => LoopText(p.Loop)
                    };
                    diagnostics.WriteLine(Clean(label));
                });
            return result == null ? "Loop paused. No check started." : result.Answer?.Content ?? "";
        }, chat.First, token);
        chat.First = false;
    }
}
