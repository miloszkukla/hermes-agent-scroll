using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string MixtureRefusal =
        "Type /moa at the idle prompt of a private local chat. Nothing was sent or changed.";
    private const string MixtureDraftHint =
        "Mixture draft held in this terminal. Use /moa --draft for two fresh reviews or /moa --discard to forget it.";
    private const string MixturePrefix = "/moa -- ";

    private sealed record MixtureDraft(string? SessionId, string? Workspace, string? Model, string Prompt, MixturePreset Preset)
    {
        public override string ToString() => "Unsent mixture question";
    }

    private static bool AllowedWhileMixtureHeld(string line)
    {
        var (command, _) = SplitCommand(line);
        if (command is "/moa" or "/usage" or "/help" or "/?" or "/status" or "/pause" or "/quit" or "/exit" or
            "/palette" or "/redraw" or "/v" or "/version" or "/debug" or "/fast" or "/verbose" or "/focus" || DisplayCommand(command)) return true;
        return command is "/q" or "/queue" && QueueCommand.Parse(line).Action is
            QueueAction.List or QueueAction.Hold or QueueAction.Clear or QueueAction.Remove;
    }

    private void CheckMixtureChat(Conversation chat)
    {
        if (!PrivateWriteTerminal || chat.Session != null &&
            _host.Store.Get(chat.Session.Id) is not { ApiManaged: false, Archived: false })
            throw new InvalidOperationException(MixtureRefusal);
    }

    private void CheckMixtureInput(Conversation chat, bool editing = false)
    {
        CheckMixtureChat(chat);
        if (chat.Files.Count != 0 || !string.IsNullOrEmpty(chat.Skill))
            throw new InvalidOperationException("Send or detach pending files and use staged skills before starting a mixture.");
        if (chat.Held != null || chat.ReferenceDraft != null || !editing && chat.Rewind != null ||
            chat.Session != null && chat.Parked.ContainsKey(chat.Session.Id))
            throw new InvalidOperationException("Resolve the pending /draft before starting a mixture.");
        if (chat.Permit != null || chat.Session != null && _host.Store.QueuedInputs(chat.Session.Id).Count != 0)
            throw new InvalidOperationException("Resolve the pending queue before starting a mixture.");
    }

    private MixtureDraft NewMixtureDraft(Conversation chat, string prompt)
    {
        if (chat.Mixture != null) throw new InvalidOperationException(MixtureDraftHint);
        var preset = _host.Mixtures.Read() ?? throw new InvalidOperationException("Run hermes-dotnet moa setup first.");
        _host.Mixtures.ValidateQuestion(preset, prompt);
        return new(chat.Session?.Id, chat.Workspace, chat.Model, prompt, preset);
    }

    private void StageMixtureEdit(Conversation chat, RewindEdit edit, string text)
    {
        CheckMixtureInput(chat, editing: true);
        if (!text.StartsWith(MixturePrefix, StringComparison.Ordinal))
            throw new ArgumentException("Keep the /moa -- prefix to stage a mixture question, or cancel the edit.");
        var draft = NewMixtureDraft(chat, text[MixturePrefix.Length..]);
        if (edit.Selection != null) OpenRewindBranch(chat, edit.Selection);
        chat.Mixture = draft with { SessionId = chat.Session?.Id };
        chat.Rewind = null;
        diagnostics.WriteLine(MixtureDraftHint);
    }

    private async Task MixtureSlashAsync(Conversation chat, string argument, CancellationToken token)
    {
        CheckMixtureChat(chat);
        if (argument.Length == 0 || argument.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            ShowMixture(chat);
            return;
        }
        if (argument == "--discard")
        {
            if (chat.Mixture == null) throw new InvalidOperationException("There is no held mixture draft.");
            chat.Mixture = null;
            diagnostics.WriteLine("Discarded the mixture draft.");
            return;
        }
        if (argument.Equals("setup", StringComparison.OrdinalIgnoreCase) || argument.Equals("clear", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use hermes-dotnet moa setup or hermes-dotnet moa clear in a private shell.");

        CheckMixtureInput(chat);
        _host.Pause.EnsureRunning();
        MixtureDraft draft;
        if (argument == "--draft")
            draft = chat.Mixture ?? throw new InvalidOperationException("There is no held mixture draft.");
        else
        {
            if (argument.StartsWith("-- ", StringComparison.Ordinal)) argument = argument[3..];
            else if (argument.StartsWith('/') || argument.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Use /moa -- TEXT for literal text beginning with a slash or option.");
            draft = NewMixtureDraft(chat, argument);
        }
        if (draft.SessionId != chat.Session?.Id || draft.Workspace != chat.Workspace || draft.Model != chat.Model)
            throw new InvalidOperationException("The selected conversation changed. Discard the draft and enter the question again.");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_turnLock)
        {
            if (_turn != null) throw new InvalidOperationException(MixtureRefusal);
            _turn = lifetime;
        }
        try
        {
            chat.Mixture = draft;
            var result = await _host.RunMixtureAsync(draft.SessionId, draft.Workspace, draft.Model, draft.Prompt,
                draft.Preset, Confirm, lifetime.Token);
            if (result == null)
            {
                diagnostics.WriteLine("Advisor requests declined. Nothing sent.");
                return;
            }

            var session = _host.Store.Get(result.SessionId);
            if (session is not { Archived: false, ApiManaged: false } ||
                draft.SessionId != null && result.SessionId != draft.SessionId)
                throw new InvalidOperationException("This mixture conversation is no longer available.");
            if (chat.Session == null) diagnostics.WriteLine($"Session {session.Id}");
            chat.Session = session;
            chat.Mixture = result.Committed ? null : draft with { SessionId = session.Id };
            diagnostics.WriteLine(Clean(result.Notice));
            if (result.Committed)
            {
                chat.First = false;
                output.WriteLine(TerminalText.Visible(result.Answer, TerminalSecrets(), 16_384, multiline: true));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            diagnostics.WriteLine("Mixture interrupted.");
        }
        finally
        {
            lock (_turnLock) _turn = null;
            if (chat.Mixture != null) diagnostics.WriteLine(MixtureDraftHint);
            if (!token.IsCancellationRequested) DiscardTerminalInput(token);
        }

        async Task<bool> Confirm(ApprovalRequest request, CancellationToken cancellation)
        {
            using var approval = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
            CheckMixtureInput(chat);
            if (!await ApproveTerminalSelectionAsync(request, approval.Token)) return false;
            approval.Token.ThrowIfCancellationRequested();
            CheckMixtureInput(chat);
            return true;
        }
    }
}
