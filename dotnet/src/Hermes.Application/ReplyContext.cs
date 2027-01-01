using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

namespace Hermes.Application;

/// <summary>Local display metadata. It grants no permission to send another turn.</summary>
public sealed record ReplyQuote(long SourceSequence, string Author, string Excerpt);

/// <summary>One reviewed excerpt of a committed message in this window's private chat.</summary>
public sealed class ReplySelection
{
    internal object Issuer { get; }
    internal ReplyWrite Write { get; }
    internal byte[] Binding { get; }
    internal string Prefix { get; }
    internal long ActiveSequence { get; set; }
    public string SessionId => Write.Source.Chat.SessionId;
    public long SourceSequence => Write.Source.Sequence;
    public string Author => Write.Source.Author;
    public string Excerpt => Write.Excerpt;

    internal ReplySelection(object issuer, ReplyWrite write, byte[] binding)
    {
        Issuer = issuer;
        Write = write;
        Binding = binding;
        string who = Author == "assistant" ? "your earlier reply" : "their own earlier message";
        string text = Excerpt.Replace("[Reply context]", "(Reply context)", StringComparison.OrdinalIgnoreCase)
            .Replace("[End reply context]", "(End reply context)", StringComparison.OrdinalIgnoreCase);
        Prefix = $"[Reply context] The user is replying to {who}. Quoted excerpt:\n> {text}\n[End reply context]\n\n";
    }

    // Only the per-request projection receives the note. The compressor, summaries,
    // tool execution, provider handoffs and future turns all see the literal transcript.
    internal IReadOnlyList<ChatMessage> Project(IReadOnlyList<ChatMessage> selected, ChatMessage submitted)
    {
        var request = selected.ToArray();
        int at = Array.FindLastIndex(request, m => m.Sequence == submitted.Sequence && m.Role == "user");
        if (at >= 0)
        {
            // Provider normalization may coalesce adjacent human messages. Preserve that prefix.
            string content = request[at].Content;
            int start = content.Length - submitted.Content.Length;
            if ((start == 0 || start >= 2 && content.AsSpan(start - 2, 2).SequenceEqual("\n\n")) &&
                content.EndsWith(submitted.Content, StringComparison.Ordinal))
            {
                request[at] = request[at] with { Content = content.Insert(start, Prefix) };
                return request;
            }
        }
        throw new InvalidOperationException("The selected context no longer fits this reply. Shorten it or choose a larger context.");
    }
}

public sealed partial class AgentHost
{
    private readonly object _replyIssuer = new();

    internal static string ReplyExcerpt(string text) => SessionStore.ReplyExcerpt(text);

    internal static bool CanQuote(ChatMessage source) =>
        source is { Sequence: > 0, Timestamp: not null, Role: "user" or "assistant", IsError: false,
            ToolCallId: null, ToolName: null, ToolCalls: not { Count: > 0 }, Attachments: not { Count: > 0 } } &&
        !string.IsNullOrWhiteSpace(source.Content) && source.Content.Length <= SessionStore.ReplySourceBytes &&
        Encoding.UTF8.GetByteCount(source.Content) <= SessionStore.ReplySourceBytes &&
        !source.Content.Contains("--- Attached Context ---", StringComparison.Ordinal) &&
        !LiveReplyShare.ContainsInvitation(source.Content) && VisibleQuoteText(source.Content) &&
        SessionStore.IsQuoteBody(source.Role, source.Content);

    private static bool VisibleQuoteText(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format ||
                Rune.IsControl(rune) && rune.Value is not ('\n' or '\r' or '\t')) return false;
        return true;
    }

    private static InvalidOperationException ReplyChanged() =>
        new("The private chat, provider or selected excerpt changed. Select the quotation again.");

    public ReplySelection PrepareReply(string sessionId, ChatMessage source, string? selectedText = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!CanQuote(source)) throw new ArgumentException("Choose a visible, complete text message.");
        string selected = selectedText ?? source.Content;
        int offset = source.Content.IndexOf(selected, StringComparison.Ordinal);
        if (offset < 0 || string.IsNullOrWhiteSpace(selected) || !VisibleQuoteText(selected))
            throw new ArgumentException("Select text from this message exactly as it was sent.");
        if (ChatInUse(sessionId)) throw ReplyChanged();
        var anchor = Store.CaptureQuote(sessionId, source);
        string excerpt = SessionStore.ReplyExcerpt(selected);
        lock (_settingsLock)
        {
            var provider = ReplyProvider(anchor);
            if (RedactCredentials(source.Content) != source.Content || RedactCredentials(selected) != selected ||
                RedactCredentials(excerpt) != excerpt)
                throw new InvalidOperationException("Choose an excerpt without credentials.");
            return new(_replyIssuer, new(anchor, offset, selected.Length, excerpt), OptionsBinding(provider, "reply"));
        }
    }

    public IReadOnlyDictionary<long, ReplyQuote> Replies(string sessionId, IReadOnlyList<long> messageIds)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var ids = messageIds.Where(id => id > 0).Distinct().Take(513).ToArray();
        if (ids.Length > 512) throw new ArgumentOutOfRangeException(nameof(messageIds));
        var result = new Dictionary<long, ReplyQuote>();
        if (ids.Length == 0) return result;
        foreach (var row in Store.QuoteRows(sessionId, ids))
            if (!string.IsNullOrWhiteSpace(row.Excerpt) && VisibleQuoteText(row.Excerpt) &&
                !LiveReplyShare.ContainsInvitation(row.Excerpt) && RedactCredentials(row.Excerpt) == row.Excerpt)
                result[row.Message] = new(row.Source, row.Author, row.Excerpt);
        return result;
    }

    private ProviderOptions ReplyProvider(ReplySource source)
    {
        if (source.Chat.Route != RouteFor(_settings) || source.Chat.Model is not { Length: > 0 } model)
            throw ReplyChanged();
        return OptionsProvider(model);
    }

    private ProviderOptions ReplyProviderForTurn(ReplySelection quote, ProviderOptions primary) => primary with
    {
        AllowRequestRetries = false,
        BeforeRequestAsync = token =>
        {
            token.ThrowIfCancellationRequested();
            CheckReply(quote, primary, committed: true);
            return Task.CompletedTask;
        }
    };

    private IReadOnlyList<ChatMessage> AppendReply(ReplySelection quote, ProviderOptions primary,
        IReadOnlyList<ChatMessage> pending, PromptPolicy? policy, string? initialTitle)
    {
        lock (_settingsLock)
        {
            CheckReply(quote, primary);
            return Store.AppendBatch(quote.SessionId, pending, null, policy, initialTitle, quote: quote.Write);
        }
    }

    private void CheckReply(ReplySelection reply, ProviderOptions? primary = null, bool committed = false)
    {
        if (reply.Issuer != _replyIssuer) throw ReplyChanged();
        lock (_settingsLock)
        {
            var write = reply.Write;
            var provider = ReplyProvider(write.Source);
            if (primary != null && primary != provider ||
                !CryptographicOperations.FixedTimeEquals(OptionsBinding(provider, "reply"), reply.Binding))
                throw ReplyChanged();
            var body = Store.ReviewQuote(write.Source, committed ? reply.ActiveSequence : null);
            if (write.Start < 0 || write.Length < 1 || write.Start > body.Length - write.Length ||
                SessionStore.ReplyExcerpt(body.AsSpan(write.Start, write.Length)) != reply.Excerpt ||
                RedactCredentials(reply.Excerpt) != reply.Excerpt) throw ReplyChanged();
        }
    }

    private static void ValidateReply(string sessionId, string text, TurnCallbacks callbacks,
        IReadOnlyList<ChatAttachment>? attachments, bool unattended, AccessMode? accessOverride, bool workspaceOnly,
        string? modelOverride, string? expectedWorkspace, QueueClaim? queued)
    {
        if (callbacks.Reply?.SessionId != sessionId || unattended || workspaceOnly || modelOverride != null ||
            accessOverride != null || expectedWorkspace != null || queued != null || attachments is { Count: > 0 } ||
            callbacks.MessagingStyle || callbacks.AllowDelegation || callbacks.WorkerScope != null ||
            callbacks.LiveReply != null || callbacks.Browser != null || callbacks.ReviewSnapshot != null ||
            callbacks.WorkspaceInput != null || callbacks.RecalledInput != null || callbacks.Steering != null ||
            callbacks.Fast != null || callbacks.Reasoning != null || string.IsNullOrWhiteSpace(text) ||
            text.AsSpan().TrimStart().StartsWith('/') || StandingGoalPrompt.IsAutomatic(text) ||
            AttachedContext.IsExpanded(text) || WorkspaceReferences.HasReferences(text))
            throw new InvalidOperationException("Send a plain text reply in the same private chat without a queue or other modes.");
    }
}
