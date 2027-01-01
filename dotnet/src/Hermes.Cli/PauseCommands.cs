using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string PausedError = "Hermes is paused. New work is on hold.";
    private sealed record HeldInput(string? Question, string? TypedLine, string? Shortcut, RewindEdit? Edit);

    private int HoldInput(Conversation chat, string? question, string? typedLine, string? shortcut,
        RewindEdit? edit, bool reported = false)
    {
        if (!reported)
        {
            if (_args.StreamJson || _args.Json)
                TurnResult(chat.Session?.Id, chat.Model ?? chat.Session?.Model ?? _host.Settings.Model, 1, "", PausedError);
            else diagnostics.WriteLine(CanReviewLocalInput ? Clean(PauseText(_host.Pause.Read())) : PausedError);
        }
        if (CanReviewLocalInput)
        {
            if (chat.SendingBusyDraft is { } id && chat.BusyDrafts.ContainsKey(id))
            {
                diagnostics.WriteLine(BusyDraftHint);
                return 1;
            }
            chat.ReferenceDraft = null;
            chat.Rewind = null;
            if (edit == null && _editor?.RestoredSteering == true) typedLine = null;
            chat.Held = new(question, typedLine, shortcut, edit);
            diagnostics.WriteLine("Not sent. After resuming, use /draft to retry this input or type another message to replace it.");
        }
        return 1;
    }

    private async Task SubmitHeldAsync(Conversation chat, HeldInput held, CancellationToken token)
    {
        _host.Pause.EnsureRunning();
        chat.Held = null;
        if (held.Edit != null)
        {
            chat.Rewind = held.Edit with { Text = EditableText(held.Question ?? "") };
            return;
        }
        // Keep command-line input literal and request a fresh approval for references typed at the terminal.
        await SubmitConversationAsync(chat, held.Question, token, typedLine: held.TypedLine, shortcut: held.Shortcut);
    }

    // Operator controls must also work if the profile settings or chat database cannot be loaded.
    private int PauseCommand()
    {
        bool engage = _args.Command == "pause", status = engage && _args.Action == "status";
        if (_args.At(status ? 2 : 1) != null || _args.Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Use pause [--reason TEXT] [--all], pause status or resume [--all]. Use chat --resume ID for a chat.");
        foreach (string key in _args.Keys)
        {
            if (key is "home" or "profile" or "json" or "format" or "quiet") continue;
            if (!status && (key == "all" || engage && key == "reason")) continue;
            throw new ArgumentException($"Unsupported pause control option --{key}.");
        }

        var profile = new Profile(_args.Get("home"), _args.Get("profile") ?? "default");
        var pause = new DispatchPause(profile);
        bool global = _args.Has("all");
        bool resumed = false;
        if (!status)
        {
            if (engage) pause.Engage(_args.Get("reason"), global);
            else resumed = pause.Resume(global);
        }
        var state = pause.Read();
        return Print(new
        {
            profile = profile.Name, paused = state.IsPaused, state.ProfilePaused, state.GlobalPaused,
            state.Reason, state.EngagedAt
        }, PauseText(state, resumed));
    }

    private static string PauseText(PauseState state, bool resumed = false)
    {
        if (!state.IsPaused) return resumed ? "Hermes resumed. New work can start." : "Hermes is not paused. New work can start.";
        string resume = state.GlobalPaused ? state.ProfilePaused
            ? "Both pauses are active. Use hermes-dotnet resume --all and resume for this profile."
            : "All profiles are paused. Use hermes-dotnet resume --all for this home."
            : "Use /pause off or hermes-dotnet resume for this profile.";
        return $"{state.Notice} Running turns can finish.\n{resume}";
    }

    private void PauseSlash(string argument, bool active = false)
    {
        if (!(CanReviewLocalInput || _args.Command == "local" && LocalTerminal) ||
            _args.Has("gateway") || !active && _editor?.RestoredSteering == true)
            throw new InvalidOperationException("Use /pause in an interactive private local chat.");
        var pause = _host.Pause;
        bool resumed = false;
        switch (argument.ToLowerInvariant())
        {
            case "status": break;
            case "off" or "resume" or "stop" or "disengage": resumed = pause.Resume(); break;
            case "--all": throw new ArgumentException("Use hermes-dotnet pause --all outside the chat.");
            default: pause.Engage(argument.Length == 0 ? null : argument); break;
        }
        (active ? diagnostics : output).WriteLine(Clean(PauseText(pause.Read(), resumed)));
    }
}
