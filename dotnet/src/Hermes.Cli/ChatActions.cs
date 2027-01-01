using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<int> SubmitConversationAsync(Conversation chat, string? question, CancellationToken token,
        ChatMessage? retry = null, ReviewedWorkspaceInput? review = null, string? typedLine = null, string? shortcut = null,
        LiveReplyShare? liveReply = null, FastSelection? fast = null, BrowserConnection? browser = null, ReasoningSelection? reasoning = null)
    {
        if (chat.Browser != browser) throw new InvalidOperationException(ReaderOnly);
        if (retry == null && _host.Pause.IsPaused)
            return HoldInput(chat, question, typedLine, shortcut, chat.Rewind);
        string prefix = string.IsNullOrEmpty(chat.Skill) ? "" : chat.Skill + "\n\n";
        if (shortcut != null) prefix += shortcut + (string.IsNullOrEmpty(question) ? "" : "\n\n");
        if (retry == null)
        {
            chat.Held = null;
            chat.ReferenceDraft = null;
            if (typedLine != null && CanReviewLocalInput && (chat.Rewind != null || _editor?.RestoredSteering != true) &&
                question != null && WorkspaceReferences.HasReferences(question))
            {
                review = await ReviewTypedReferencesAsync(chat, question, typedLine, prefix, token, shortcut);
                if (review == null) return 0;
                if (_host.Pause.IsPaused)
                    return HoldInput(chat, question, typedLine, shortcut, chat.Rewind);
            }
        }
        bool editing = chat.Rewind != null;
        if (chat.Rewind?.Selection is { } selected)
            review = OpenRewindBranch(chat, selected, review);
        chat.Rewind = null;
        chat.Session ??= typedLine != null && PrivateWriteTerminal
            ? _host.CreateInteractiveChat(null, chat.Workspace, chat.Model, reasoning)
            : _host.CreateChat(null, chat.Workspace, chat.Model);
        string text = review?.Message ?? retry?.Content ?? prefix + question;
        var attachments = retry == null ? (chat.Files.Count == 0 ? null : chat.Files.ToArray()) : retry.Attachments;
        string id = chat.Session.Id;
        bool held = false;
        chat.QueueHeld = false;
        chat.Permit = null;
        int code = await RunTurnAsync(id, chat.Model ?? chat.Session.Model ?? _host.Settings.Model,
            (callbacks, ct) => NativeTurnAsync(chat, id, text, chat.Model, attachments,
                callbacks with { Personality = chat.Personality, OfferFallbacks = Interactive && CanAsk && liveReply == null && fast == null && browser == null && reasoning == null,
                    Browser = browser, ReviewSnapshot = browser == null ? null : ApproveTerminalSelectionAsync,
                    WorkspaceInput = review, LiveReply = liveReply, Fast = fast, Reasoning = reasoning }, ct), chat.First, token,
            onPaused: () => held = true);
        if (browser != null && code != 0)
        {
            chat.DisconnectReader();
            diagnostics.WriteLine(BrowserCommand.Disconnected);
        }
        if (reasoning != null && code != 0)
        {
            chat.Reasoning = null;
            diagnostics.WriteLine("Reasoning choice cleared. Review /reasoning again before a new direct message.");
        }
        if (fast != null && code != 0)
        {
            chat.Fast = null;
            diagnostics.WriteLine("Speed choice cleared. Review /fast again before a new direct message.");
        }
        if (held && retry == null)
            return HoldInput(chat, question, typedLine, shortcut, editing ? new(null, "") : null, reported: true);
        if (retry == null)
        {
            chat.Skill = null;
            chat.Files.Clear();
        }
        chat.First = false;
        if (code == 0 && chat.Permit != null)
            return await DrainPrivateQueueAsync(chat, token);
        chat.Permit = null;
        return code;
    }

    private async Task RetryAsync(Conversation chat, SessionInfo source, CancellationToken token)
    {
        _host.Pause.EnsureRunning();
        if (source.Archived)
            throw new InvalidOperationException("Restore this archived chat before retrying.");
        var prompt = _host.Store.Messages(source.Id).LastOrDefault(m => m.Role == "user") ??
            throw new InvalidOperationException("There is no user message to retry.");
        if (_host.Store.IsMixturePrompt(source.Id, prompt.Sequence))
            throw new InvalidOperationException("This question used a mixture. Use /rewind to stage it for two fresh reviews.");
        GuardUnreviewedReplay(prompt.Content);
        if (Hermes.Context.StandingGoalPrompt.IsAutomatic(prompt.Content))
            throw new InvalidOperationException("Review the automatic prompt with /goal show or /loop status before resuming.");
        if (string.IsNullOrWhiteSpace(prompt.Content) && prompt.Attachments is not { Count: > 0 })
            throw new InvalidOperationException("The saved prompt is empty.");
        if (!_host.Settings.Vision && prompt.Attachments?.Any(a => a.MediaType.StartsWith("image/", StringComparison.Ordinal)) == true)
            throw new InvalidOperationException("Enable image input on a vision-capable model before retrying this prompt.");
        token.ThrowIfCancellationRequested();

        // Copy only the original prefix. Repeating the text starts a fresh turn with normal tool approvals.
        SessionInfo branch;
        ReviewedWorkspaceInput? review = null;
        if (AttachedContext.IsExpanded(prompt.Content))
        {
            if (!CanReviewLocalInput)
                throw new InvalidOperationException("Retrying an attached workspace snapshot requires an interactive terminal.");
            var decision = await _host.ReviewWorkspaceInputAsync(source.Id, prompt.Content, source.Workspace, chat.Model,
                ApproveReferencesAsync, token, saved: true);
            if (decision == null)
            {
                diagnostics.WriteLine("Retry declined. The current conversation is unchanged.");
                return;
            }
            _host.Pause.EnsureRunning();
            (branch, review) = _host.BranchForReviewedRetry(source.Id, prompt, decision);
        }
        else branch = _host.Store.BranchBefore(source.Id, prompt.Sequence);
        chat.SwitchTo(branch, inheritStyle: true);
        diagnostics.WriteLine(Clean($"Retrying in a branch. The original conversation is {source.Id}."));
        await SubmitConversationAsync(chat, null, token, prompt, review);
    }

    private void Personality(Conversation chat, string name)
    {
        if (name.Length == 0 || name.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            output.WriteLine($"Personality • {chat.Personality}");
            output.WriteLine(string.Join(", ", Personalities.Names));
            return;
        }
        chat.Personality = Personalities.Normalize(name);
        output.WriteLine($"Personality • {chat.Personality}");
    }

    private static (string Command, string Argument) SplitCommand(string line)
    {
        var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (parts.FirstOrDefault()?.ToLowerInvariant() ?? "", parts.ElementAtOrDefault(1) ?? "");
    }

    private Dictionary<string, string> SkillCommands()
    {
        if (!_host.Settings.Allows(Toolset.Skills))
            return [];
        var commands = _host.Library.Skills.List().Where(s => !CommandHelp.Retired("/" + s.Name))
            .ToDictionary(s => "/" + s.Name, s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in commands.Values.ToArray())
        {
            commands.TryAdd("/" + name.Replace('_', '-'), name);
            commands.TryAdd("/" + name.Replace('-', '_'), name);
        }
        return commands;
    }

    private async Task<string> LoadSkillsAsync(IEnumerable<string> names, bool headings, CancellationToken token)
    {
        var guides = new List<string>();
        foreach (var name in names)
        {
            if (!_host.Settings.Allows(Toolset.Skills))
                throw new InvalidOperationException("The Skills toolset is disabled in this profile.");
            string text = await _host.Library.Skills.ReadForUseAsync(name, token);
            guides.Add(headings ? $"[Selected skill {name}]\n{text}" : text);
        }
        return string.Join("\n\n", guides);
    }

    private async Task InvokeSkillsAsync(Conversation chat, string command, string argument, string line, CancellationToken token)
    {
        var commands = SkillCommands();
        if (!commands.TryGetValue(command, out string? first))
            throw new ArgumentException("Unknown command. Type /help or /skills to list available commands.");

        var names = new List<string> { first };
        while (names.Count < 5 && argument.StartsWith('/'))
        {
            var (key, rest) = SplitCommand(argument);
            if (IsBundleControl(key))
                throw new ArgumentException("Use a bundle on its own, without a stack of skills.");
            if (!commands.TryGetValue(key, out string? next) || names.Contains(next))
                break;
            GuardUnreviewedReplay(argument);
            names.Add(next);
            argument = rest;
        }
        GuardUnreviewedReplay(argument);
        // Resolve all guides before touching the conversation or consuming attachments.
        string loaded = await LoadSkillsAsync(names, true, token);
        diagnostics.WriteLine("Using skills • " + string.Join(", ", names));
        await SubmitConversationAsync(chat, argument, token, typedLine: line, shortcut: loaded);
    }
}
