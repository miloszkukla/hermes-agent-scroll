using System.Globalization;
using System.Text;
using Hermes.Context;

namespace Hermes.Messaging;

public enum MessagingCommand { Personality, Retry, Undo, Context, Compress, Insights, Model, New, Title, Resume, Branch }

public sealed record MessagingControl(MessagingCommand Command, string Argument = "")
{
    // The journal answers /resume listings and searches locally. A request delivered to
    // the conversation handler has already resolved to a change of active conversation.
    public bool CanRunWhenPaused => Command switch
    {
        MessagingCommand.Context or MessagingCommand.Insights => true,
        MessagingCommand.Model or MessagingCommand.Personality => Argument is "" or "list",
        MessagingCommand.Title => Argument.Length == 0,
        MessagingCommand.Compress => ParseCompression()?.Preview == true,
        _ => false
    };

    public bool ValidTitle() => Argument.Length is > 0 and <= 200 && Argument.EnumerateRunes().Count() <= 100 &&
        !string.IsNullOrWhiteSpace(Argument) && !Argument.StartsWith("--", StringComparison.Ordinal) &&
        !Argument.EnumerateRunes().Any(c => Rune.IsControl(c) || c.Value is '@' or '<' or '>' or '\u2028' or '\u2029' or '\ufffc' ||
            Rune.GetUnicodeCategory(c) == UnicodeCategory.Format);

    public bool TryDays(out int days)
    {
        days = 30;
        if (Command != MessagingCommand.Insights) return false;
        if (Argument.Length == 0) return true;
        string value = Argument.Trim().ToLowerInvariant();
        if (value.Length > 0 && value[0] is >= '\u2012' and <= '\u2015') value = "--" + value[1..];
        if (value.StartsWith("--days ", StringComparison.Ordinal)) value = value[7..].Trim();
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out days) && days is >= 1 and <= 3650;
    }

    public CompressionRequest? ParseCompression()
    {
        if (Command != MessagingCommand.Compress || Argument.Length > 256 || Argument.Any(char.IsControl)) return null;
        try { return CompressionRequest.Parse(Argument); }
        catch (ArgumentException) { return null; }
    }
}

/// <summary>Changes to the selected conversation, model or style commit with the queued reply.</summary>
public sealed record MessagingControlResult(string Reply, string? SessionId = null, string? Personality = null,
    MessagingModelSelection? Model = null);

public delegate Task<MessagingControlResult> MessagingControlHandler(string? sessionId, IncomingMessage message,
    MessagingControl request, CancellationToken cancellationToken);

internal static partial class ChatControl
{
    internal const string Stop = "stop";
    internal const string Start = "start";
    internal const string WhoAmI = "whoami";
    internal const string Mute = "mute";
    internal const string Footer = "footer";
    internal const string Help = "help";
    internal const string Status = "status";
    internal const string Reset = "reset";
    internal const string Usage = "usage";
    internal const string Control = "control";
    internal const string Platforms = "platforms";
    internal const string Invalid = "invalid";
    internal const string Idle = "No turn is running in this chat.";
    internal const string Stopped = "Stopped this chat's turn and cleared earlier queued messages. Send a message to continue.";
    internal const string HelpText = """
        Send a message to chat. Type a command by itself.
        /stop or /cancel — stop this turn and clear queued messages in this chat
        /usage — show recorded token usage for this conversation
        /insights [days] — show activity in this chat and thread across conversations
        /model [alias] — list operator-approved models, select one or use reset
        /context [all] — estimate the context window and remaining space
        /compress [focus] — summarize older turns (may incur charges). Use --preview for a local estimate or --keep N to retain recent exchanges
        /personality [name] — list or select a style, or use none to clear it
        /undo [N] — continue from before the last N turns
        /retry — ask the model again about the last prompt (may incur charges)
        /new [name] or /reset — start a new conversation, stopping any active turn
        /title [name] — show or set the current conversation name
        /resume — list named chats here. Use /resume full for unnamed chats, /resume search WORD or /resume NAME
        /branch [name] or /fork — continue on an independent copy in this chat
        /whoami — check your access and sender identity
        /topic, /sethome and /handoff — private Telegram controls only
        /mute [on|off|30m|status] or /unmute — silence your ordinary messages here
        /footer [on|off|status] — show the selected model alias and reply time
        /status — check this chat
        /help — show this list
        You can also use ! instead of /.
        """;

    internal static string? Read(IncomingMessage message) => Read(message, out _);

    internal static string? Read(IncomingMessage message, out MessagingControl? request) => Read(message, out request, out _);

    internal static string? Read(IncomingMessage message, out MessagingControl? request, out string option)
    {
        request = null;
        option = "";
        if (TransferControl.Reserved(message.Text)) return TransferControl.Command;
        if (PlatformControls.Reserved(message.Text)) return Platforms;
        if (message.Voice != null)
            return null;
        string text = message.Text.Trim();
        if (text.Length < 2 || text[0] is not ('/' or '!'))
            return null;
        int split = text.IndexOfAny([' ', '\n', '\r', '\t']);
        string name = text[1..(split < 0 ? text.Length : split)].ToLowerInvariant();
        if (name is "help" or "commands" or "?")
            return Help;
        if (name == Start) return Start;
        if (name is Mute or "unmute" or Footer)
        {
            if (split >= 0)
            {
                var argument = text[(split + 1)..];
                if (name == "unmute" || argument.Length > 64 || text[split] is '\n' or '\r' || argument.Any(char.IsControl))
                    return Invalid;
                option = argument.Trim().ToLowerInvariant();
            }
            if (name == "unmute") option = "off";
            return name == Footer ? Footer : Mute;
        }
        if (name is "new" or "reset" or "title" or "resume" or "sessions" or "session" or "switch" or "branch" or "fork")
        {
            if (split >= 0 && text.AsSpan(split).IndexOfAny('\n', '\r') >= 0) return Invalid;
            string value = split < 0 ? "" : text[(split + 1)..].Trim();
            if (value.Length > 256 || value.Any(char.IsControl)) return Invalid;
            value = string.Join(' ', value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (name is "new" or "reset" && value.Length == 0) return Reset;
            if (name is "branch" or "fork" && value.Split(' ', 2)[0].Equals("--here", StringComparison.OrdinalIgnoreCase))
                value = value[6..].TrimStart();
            request = name switch
            {
                "new" or "reset" => new(MessagingCommand.New, value),
                "title" => new(MessagingCommand.Title, value),
                "branch" or "fork" => new(MessagingCommand.Branch, value),
                _ => new(MessagingCommand.Resume, value)
            };
            if (request.Command != MessagingCommand.Resume && value.Length != 0 && !request.ValidTitle())
            {
                request = null;
                return Invalid;
            }
            return request.Command == MessagingCommand.New ? Reset : Control;
        }
        if (name is "compress" or "compact" or "insights" or "model")
        {
            if (split >= 0 && text.AsSpan(split).IndexOfAny('\n', '\r') >= 0) return Invalid;
            string value = split < 0 ? "" : text[(split + 1)..].Trim();
            if (value.Length > 256 || value.Any(char.IsControl)) return Invalid;
            request = name switch
            {
                "compress" or "compact" => new(MessagingCommand.Compress, value),
                "insights" => new(MessagingCommand.Insights, value),
                _ => new(MessagingCommand.Model, value.ToLowerInvariant())
            };
            if (request.Command == MessagingCommand.Insights && !request.TryDays(out _) ||
                request.Command == MessagingCommand.Compress && request.ParseCompression() == null ||
                request.Command == MessagingCommand.Model && value != "" && !MessagingModels.ValidAlias(request.Argument))
            {
                request = null;
                return Invalid;
            }
            return Control;
        }
        if (name is "personality" or "context" or "ctx" or "undo" or "retry")
        {
            string value = split < 0 ? "" : text[(split + 1)..].Trim().ToLowerInvariant();
            request = name switch
            {
                "personality" when value.Length <= 48 && value.All(char.IsAsciiLetter) =>
                    new(MessagingCommand.Personality, value),
                "context" or "ctx" when value is "" or "all" or "details" or "full" =>
                    new(MessagingCommand.Context, value),
                "retry" when value == "" => new(MessagingCommand.Retry),
                "undo" when value == "" || int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 =>
                    new(MessagingCommand.Undo, value),
                _ => null
            };
            return request == null ? Invalid : Control;
        }
        string? command = name switch
        {
            "stop" or "cancel" => Stop,
            "status" => Status,
            "usage" => Usage,
            WhoAmI => WhoAmI,
            _ => null
        };
        return command != null && split >= 0 ? Invalid : command;
    }

    // Stop acknowledgements must not wait on a provider that ignores cancellation.
    // The logical conversation and its session mapping remain unchanged.
    internal static string Lane(IncomingMessage message) =>
        Read(message) == Stop ? message.ScopeId + "/stop" : message.ScopeId;

    internal static string Format(MessagingUsage usage)
    {
        if (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.CachedTokens < 0 || usage.Requests < 0)
            return "Usage is unavailable for this chat.";
        if (usage.InputTokens == 0 && usage.OutputTokens == 0 && usage.Requests is null or 0)
            return "No usage recorded for this chat yet.";
        decimal total = (decimal)usage.InputTokens + usage.OutputTokens;
        string reply = FormattableString.Invariant(
            $"This conversation used {total:N0} tokens.\nInput {usage.InputTokens:N0} · Output {usage.OutputTokens:N0}");
        if (usage.CachedTokens > 0) reply += FormattableString.Invariant($"\nCached input {usage.CachedTokens:N0}");
        if (usage.Requests is long requests) reply += FormattableString.Invariant($"\nModel requests {requests:N0}");
        return reply;
    }
}
