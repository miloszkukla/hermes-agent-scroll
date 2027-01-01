using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string BusyDraftHint = "Input kept in this terminal. Use /draft to review or /draft discard.";

    private void BusyCommand(Conversation chat, string argument, bool active = false)
    {
        if (!CanReviewLocalInput || !LocalTerminal || _args.Has("gateway") || chat.Live != null || chat.Browser != null ||
            !active && (!PrivateWriteTerminal || _editor?.Recalled == true))
            throw new InvalidOperationException(BusyInputSettings.PrivateOnly);
        var mode = BusyInputSettings.Parse(argument);
        if (mode is { } choice)
        {
            if (active || chat.Permit != null) throw new InvalidOperationException(BusyInputSettings.IdleOnly);
            _host.BusyInput.Select(choice);
        }
        var selected = _host.BusyInput.Current;
        diagnostics.WriteLine("Busy input · " + BusyInputSettings.Describe(selected));
        if (chat.Reasoning != null)
        {
            diagnostics.WriteLine("Busy input is inactive for reviewed reasoning. Use /reasoning reset to re-enable it.");
            return;
        }
        diagnostics.WriteLine(selected == BusyInputMode.Default
            ? "Use /q, /steer or /stop while a reply is running."
            : "Enter applies to new plain text only. Use /busy default to restore ordinary controls.");
        if (_editor == null) diagnostics.WriteLine("In-turn typing requires the interactive key editor.");
    }

    private static bool BusyDraftCommand(Conversation chat, string line) =>
        chat.Session is { } session && chat.BusyDrafts.ContainsKey(session.Id) &&
        (line == "/draft" || line == "/draft discard");

    private async Task ReviewBusyDraftAsync(Conversation chat, string command, CancellationToken token)
    {
        if (!PrivateWriteTerminal || chat.Session is not { } selected || chat.Live != null || chat.Browser != null || _editor == null)
            throw new InvalidOperationException(BusyInputSettings.PrivateOnly);
        string id = selected.Id;
        string draft = chat.BusyDrafts[id];
        if (command == "/draft discard")
        {
            chat.BusyDrafts.Remove(id);
            diagnostics.WriteLine("Discarded this chat's busy draft.");
            return;
        }

        void Check()
        {
            if (chat.Session?.Id != id || chat.Permit != null || chat.Held != null || chat.ReferenceDraft != null ||
                chat.Files.Count != 0 || !string.IsNullOrEmpty(chat.Skill) || chat.Parked.ContainsKey(id) ||
                chat.Mixture != null || chat.Rewind != null || chat.Live != null || chat.Browser != null || _host.Pause.IsPaused ||
                _host.ChatInUse(id) || _host.Store.Get(id) is not { ApiManaged: false, Archived: false } ||
                _host.Store.QueuedInputs(id).Count != 0)
                throw new InvalidOperationException("Resolve any pause, queued work or other draft first. " + BusyDraftHint);
        }

        if (!BusyInputSettings.Plain(draft))
        {
            diagnostics.WriteLine("This input needs a new, explicit command or attachment review. It cannot run from /draft.");
            PrintTerminalPreview(draft);
            diagnostics.WriteLine("Use /draft discard to clear this busy draft.");
            return;
        }
        Check();
        if (!await ApproveTerminalSelectionAsync(new("send_busy_draft",
            "Send as a new private turn with ordinary speed?", draft), token)) return;
        Check();
        chat.SendingBusyDraft = id;
        try { await SubmitConversationAsync(chat, draft, token, typedLine: draft); }
        finally { chat.SendingBusyDraft = null; }
    }
}
