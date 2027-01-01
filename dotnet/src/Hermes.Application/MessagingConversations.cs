using System.Globalization;
using Hermes.Context;
using Hermes.Messaging;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>Route messaging replies to isolated chat-only profiles for both native entry points.</summary>
public sealed partial class MessagingConversations(string home, Preferences settings,
    Func<ProviderOptions, IChatProvider>? createProvider = null, Func<string, string?>? read = null, Func<bool>? isPaused = null,
    AgentHost? transferOwner = null)
{
    private const string ModelUnavailable = "This chat's model selection is no longer available. Use /model to choose again or /model reset.";
    // The operator owns the pause. The conversation below lives in a separate sender profile.
    private bool Paused => MessagingHost.DispatchPaused(isPaused);

    private AgentHost Open(IncomingMessage message)
    {
        // The sender, chat, bot, platform and thread all contribute to this isolated profile.
        var profile = new Profile(Path.Combine(home, "messaging"), message.ScopeId);
        var host = new AgentHost(profile, createProvider);
        host.ConfigureTemporary(settings with
        {
            Instructions = "", Workspace = null, ReadProjectFiles = false, LastSession = null,
            Access = AccessMode.Chat, GatewayExecutable = null, GatewayProfile = null
        });
        return host;
    }

    public Task<string> CreateAsync(IncomingMessage message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Paused) throw new DispatchPausedException();
        using var host = Open(message);
        return Task.FromResult(host.CreateChat().Id);
    }

    public Task<MessagingUsage> UsageAsync(string sessionId, IncomingMessage message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var host = Open(message);
        var current = host.Store.Get(sessionId) ?? throw new KeyNotFoundException("No active conversation on this route.");
        var stats = host.Store.Usage(countsOnly: true).Sessions.SingleOrDefault(r => r.Id == sessionId);
        return Task.FromResult(stats == null
            ? new MessagingUsage(current.InputTokens, current.OutputTokens)
            : new MessagingUsage(stats.Totals.InputTokens, stats.Totals.OutputTokens, stats.Totals.CachedTokens, stats.Requests));
    }

    public async Task<string> RespondAsync(string sessionId, IncomingMessage message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Paused) return MessagingHost.PausedReply;
        if (Resolve(message) is not { } model) return ModelUnavailable;
        using var host = Open(message);
        return await SendAsync(host, sessionId, message.Text, message.Personality, model, token).ConfigureAwait(false)
            ?? MessagingHost.PausedReply;
    }

    private async Task<string?> SendAsync(AgentHost host, string sessionId, string text, string? personality,
        string model, CancellationToken token)
    {
        var callbacks = new TurnCallbacks(Personality: Personalities.Normalize(personality)) { MessagingStyle = true };
        if (Paused) return null;
        var reply = await host.SendAsync(sessionId, text, callbacks, cancellationToken: token, unattended: true,
            accessOverride: AccessMode.Chat, workspaceOnly: true, modelOverride: model);
        return reply.Content;
    }

    public async Task<MessagingControlResult> ControlAsync(string? sessionId, IncomingMessage message,
        MessagingControl request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!request.CanRunWhenPaused && Paused) return new(MessagingHost.PausedReply);
        if (request.Command == MessagingCommand.Model)
            return ModelCommand(message, request.Argument);
        if (request.Command == MessagingCommand.Personality)
        {
            string choices = string.Join(", ", Personalities.Names);
            if (request.Argument is "" or "list")
                return new($"Current style · {Personalities.Normalize(message.Personality)}\nAvailable styles · {choices}");
            string name;
            try { name = Personalities.Normalize(request.Argument); }
            catch (ArgumentException) { return new($"Unknown style. Choose one of {choices}."); }
            return new(name == "none" ? "Cleared this chat's style." : $"This chat will use the {name} style.",
                Personality: name);
        }

        if (request.Command is MessagingCommand.New or MessagingCommand.Title or MessagingCommand.Branch &&
            (request.Command != MessagingCommand.Branch || request.Argument.Length != 0) && !request.ValidTitle())
            return new("Choose a conversation name of up to 100 characters on one line.");
        if (request.Command == MessagingCommand.New || request.Command == MessagingCommand.Title && sessionId == null)
        {
            using var fresh = Open(message);
            return new($"Started a new chat · {request.Argument}", fresh.CreateChat(request.Argument).Id,
                Model: request.Command == MessagingCommand.New ? MessagingModelSelection.Reset : null);
        }
        if (request.Command == MessagingCommand.Resume)
        {
            // The messaging journal resolves names and list numbers to a committed selection.
            // Verify that the exact target still exists inside this route's isolated profile.
            using var owner = Open(message);
            if (owner.Store.Get(request.Argument) is not { Workspace: null, Archived: false, ApiManaged: false } target)
                return new("No matching conversation is available here.");
            return new("Resumed the selected conversation.", target.Id);
        }
        if (sessionId == null)
            return new("Send a message to start a chat first.");
        using var host = Open(message);
        var current = host.Store.Get(sessionId);
        if (current is not { Workspace: null, Archived: false, ApiManaged: false })
            return new("No active conversation on this route.");
        if (request.Command == MessagingCommand.Title)
        {
            host.Store.Rename(sessionId, request.Argument);
            return new($"Conversation name · {request.Argument}", sessionId);
        }
        if (request.Command == MessagingCommand.Branch)
        {
            if (!host.Store.Messages(sessionId).Any(row => row.Role == "user"))
                return new("Send a message before branching this chat.");
            token.ThrowIfCancellationRequested();
            var copy = host.Store.Branch(sessionId);
            string title = request.Argument.Length == 0 ? "Branch " + copy.Id[..8] : request.Argument;
            host.Store.Rename(copy.Id, title);
            return new($"Continuing on an independent copy here · {title}", copy.Id);
        }
        if (request.Command == MessagingCommand.Context)
            return new(ContextReport(host, current, message.Personality, request.Argument.Length != 0));
        if (request.Command == MessagingCommand.Insights)
        {
            if (!request.TryDays(out int days)) return new("Use /insights with 1 to 3650 days.");
            return new(Insights(host.Insights(days, token: token, countsOnly: true)));
        }
        if (request.Command == MessagingCommand.Compress)
            return await CompressAsync(host, sessionId, message, request, token).ConfigureAwait(false);

        int count = 1;
        if (request.Command == MessagingCommand.Undo)
        {
            if (request.Argument.Length > 0 &&
                (!int.TryParse(request.Argument, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count < 1))
                return new("Use /undo or /undo followed by a positive turn count.");
        }
        else if (request.Command != MessagingCommand.Retry || request.Argument.Length > 0)
            return new("Use /help for the available commands.");

        string? retryModel = request.Command == MessagingCommand.Retry ? Resolve(message) : null;
        if (request.Command == MessagingCommand.Retry && retryModel == null) return new(ModelUnavailable);
        var userTurns = host.Store.Messages(sessionId).Where(m => m.Role == "user" &&
            !m.Content.StartsWith(SessionStore.TransferPrefix, StringComparison.Ordinal)).ToArray();
        if (userTurns.Length == 0)
            return new("No earlier user turn is available in this chat.");
        count = Math.Min(userTurns.Length, count);
        var prompt = userTurns[^count];
        if (request.Command == MessagingCommand.Retry &&
            (prompt.Attachments is { Count: > 0 } || string.IsNullOrWhiteSpace(prompt.Content)))
            return new("The last prompt cannot be retried as text.");

        // Keep the source transcript and its usage intact. Only the message
        // journal may select the new branch, after a successful callback.
        token.ThrowIfCancellationRequested();
        if (Paused) return new(MessagingHost.PausedReply);
        var branch = host.Store.BranchBefore(sessionId, prompt.Sequence);
        if (request.Command == MessagingCommand.Undo)
            return new(count == 1 ? "Undid the last turn." : $"Undid the last {count} turns.", branch.Id);
        string? reply = await SendAsync(host, branch.Id, prompt.Content, message.Personality, retryModel!, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return reply == null ? new(MessagingHost.PausedReply) : new(reply, branch.Id);
    }

    private MessagingModels Models() => MessagingModels.Load(Path.GetFileName(Path.TrimEndingDirectorySeparator(home)),
        settings.Protocol.ToString(), settings.BaseUrl, settings.KeyVariable, read);

    private string? Resolve(IncomingMessage message) =>
        message.Model == null ? settings.Model : Models().Resolve(message.Model);

    private MessagingControlResult ModelCommand(IncomingMessage message, string argument)
    {
        if (argument is "reset" or "default")
            return new("This chat will use the default model.", Model: MessagingModelSelection.Reset);
        var models = Models();
        if (argument is "" or "list")
        {
            string current = message.Model == null ? "Current model · default" :
                models.Resolve(message.Model) != null ? $"Current model · {message.Model.Alias}" : ModelUnavailable;
            return new(current + (models.Aliases.Count == 0 ? "\nModel selection is disabled." :
                "\nAvailable aliases · " + string.Join(", ", models.Aliases) + "\nUse /model ALIAS or /model reset."));
        }
        if (models.Select(argument) is not { } selected)
            return new("That model is unavailable. Use /model for available aliases.");
        return new($"This chat will use {selected.Alias}.", Model: selected);
    }

    private static string Insights(InsightReport report)
    {
        var activity = report.Activity;
        string heading = FormattableString.Invariant($"This chat and thread · {report.From:yyyy-MM-dd} to {report.Through:yyyy-MM-dd} UTC");
        if (report.Empty) return heading + "\nNo activity recorded in this period.";
        string text = heading + FormattableString.Invariant(
            $"\nConversations · {activity.Sessions:N0}\nUser messages · {activity.UserMessages:N0}\nAssistant messages · {activity.AssistantMessages:N0}");
        text += FormattableString.Invariant(
            $"\nActive days · {report.ActiveDays:N0}\nLongest streak · {report.LongestStreak:N0} days\nModel requests · {report.Requests:N0}");
        text += FormattableString.Invariant(
            $"\nInput tokens · {report.Totals.InputTokens:N0}\nOutput tokens · {report.Totals.OutputTokens:N0}\nCached input · {report.Totals.CachedTokens:N0}");
        if (report.PeakHour is int peak) text += FormattableString.Invariant($"\nBusiest hour · {peak:00}:00 UTC");
        return text;
    }

    private async Task<MessagingControlResult> CompressAsync(AgentHost host, string sessionId, IncomingMessage message,
        MessagingControl request, CancellationToken token)
    {
        if (request.ParseCompression() is not { } options)
            return new("Use /compress [focus] or /compress --preview.");
        string? model = options.Preview ? null : Resolve(message);
        if (!options.Preview && model == null) return new(ModelUnavailable);
        if (!options.Preview && Paused) return new(MessagingHost.PausedReply);
        var result = await host.CompressAsync(sessionId, options.Focus, token, modelOverride: model,
            previewOnly: options.Preview, keepLast: options.KeepLast).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!result.Changed || result.Summary == null)
            return new(options.Preview ? "No useful compression estimated. Nothing changed." : "No context was replaced. The transcript is unchanged.");
        string heading = options.Preview ? "Local preview · no model called or history changed" :
            result.UsedFallback ? "Context compressed locally. Full history retained." : "Context compressed. Full history retained.";
        return new(heading + FormattableString.Invariant($"\nEstimated input · {result.TokensBefore:N0} → {result.TokensAfter:N0} tokens"));
    }

    private string ContextReport(AgentHost host, SessionInfo current, string? personality, bool expanded)
    {
        var active = ContextCompressor.Resume(host.Store.ActiveMessages(current.Id));
        if (active.Count == 0)
            return "No context recorded for this chat yet.";
        var history = Personalities.Apply(active, Personalities.Description(personality));
        var policy = new CompactionPolicy(settings.ContextWindow, settings.OutputTokens);
        int used = ContextCompressor.EstimateTokens(history);
        int available = Math.Max(0, policy.InputWindow - used);
        string report = FormattableString.Invariant(
            $"Estimated context · {used:N0} of {policy.ContextWindow:N0} tokens ({100d * used / policy.ContextWindow:0.#}%)");
        report += FormattableString.Invariant(
            $"\nInput space remaining · {available:N0}\nReserved for output · {settings.OutputTokens:N0}\nAuto-compression threshold · {policy.Threshold:N0}");
        if (!expanded) return report;
        report += FormattableString.Invariant($"\nActive messages · {active.Count:N0}\nOriginal messages · {current.MessageCount:N0}");
        foreach (var category in history.GroupBy(m => m.Role switch
        {
            "system" or "developer" => "Instructions",
            "assistant" => "Assistant",
            "user" => "User",
            _ => "Other"
        }))
            report += FormattableString.Invariant($"\n{category.Key} · {ContextCompressor.EstimateTokens(category.ToArray()):N0} tokens");
        return report;
    }
}
