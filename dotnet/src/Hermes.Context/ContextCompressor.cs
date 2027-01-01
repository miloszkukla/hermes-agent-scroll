using Hermes.Core;

namespace Hermes.Context;

/// <summary>A projection. Only the range (AfterSequence, ThroughSequence] may be replaced in active history.</summary>
public sealed record CompactionResult(
    IReadOnlyList<ChatMessage> Messages,
    int TokensBefore,
    int TokensAfter,
    bool Fits,
    ChatMessage? Summary = null,
    long AfterSequence = 0,
    long ThroughSequence = 0,
    bool UsedFallback = false)
{
    public bool Changed => TokensAfter < TokensBefore;
}

/// <summary>One instance per route and conversation. The caller retains the full, append-only transcript.</summary>
public sealed class ContextCompressor
{
    private readonly Func<string, CancellationToken, Task<string>>? _summarize;
    private readonly SemaphoreSlim _selection = new(1, 1);
    private ChatMessage[]? _original;
    private IReadOnlyList<ChatMessage>? _projection;
    private DateTimeOffset _retryAt;
    private int _failures;
    private bool _preserveHistory;

    public CompactionPolicy Policy { get; }
    public int Threshold => Policy.Threshold;
    public int InputWindow => Policy.InputWindow;
    public IReadOnlyList<string> KnownSecrets { private get; init; } = [];

    /// <summary>Raised only for a newly selected automatic summary covering an ordered, durable range.</summary>
    public event Action<CompactionResult>? Compacted;

    public ContextCompressor(int contextWindow = 0, int outputReserve = 0, int toolTokens = 0,
        Func<string, CancellationToken, Task<string>>? summarize = null)
        : this(new CompactionPolicy(contextWindow, outputReserve, toolTokens), summarize) { }

    public ContextCompressor(CompactionPolicy policy, Func<string, CancellationToken, Task<string>>? summarize = null)
    {
        Policy = policy;
        _summarize = summarize;
    }

    public static bool IsRefusal(string summary) => CompactionSummary.IsRefusal(summary);
    public static int EstimateTokens(IReadOnlyList<ChatMessage> messages) => TokenCounter.Messages(messages);
    public static int EstimateText(string text) => TokenCounter.Text(text);
    public static int EstimateTools(IReadOnlyList<ToolDefinition> tools) => TokenCounter.Tools(tools);

    public static IReadOnlyList<ChatMessage> Resume(IReadOnlyList<ChatMessage> messages) =>
        MessageReplay.Repair(messages);

    public static IReadOnlyList<ChatMessage> Normalize(IReadOnlyList<ChatMessage> messages) =>
        MessageReplay.Alternate(Resume(messages));

    public async Task<IReadOnlyList<ChatMessage>> SelectAsync(
        IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        await _selection.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The agent passes full history on every tool round. Reuse an existing handoff
            // only while the exact input prefix survives, including tool arguments and media.
            IReadOnlyList<ChatMessage> request = messages;
            if (_original != null && messages.Count >= _original.Length && messages.Take(_original.Length).SequenceEqual(_original))
                request = [.. _projection!, .. messages.Skip(_original.Length)];
            else
            {
                _original = null;
                _projection = null;
            }

            var result = await CompressAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!result.Fits)
                throw new InvalidOperationException(
                    $"The current request needs about {result.TokensAfter:N0} input tokens. " +
                    $"This model has room for {InputWindow:N0}. Shorten the request, reduce tools or select a larger context window.");

            if (result.Changed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Summary != null && IsDurableRange(request, result))
                    Compacted?.Invoke(result);
                _original = messages.ToArray();
                _projection = result.Messages;
            }
            return MessageReplay.Alternate(result.Messages);
        }
        finally
        {
            _selection.Release();
        }
    }

    public async Task<CompactionResult> CompressAsync(IReadOnlyList<ChatMessage> messages,
        bool force = false, string? focus = null, CancellationToken cancellationToken = default, int? keepLast = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keepLast is < 1 or > CompressionRequest.MaximumExchanges)
            throw new ArgumentOutOfRangeException(nameof(keepLast));
        if (keepLast.HasValue) force = true;
        var before = Price(messages);
        var unchanged = new CompactionResult(messages, before, before, before <= InputWindow);
        if (messages.Count == 0 || !force && (!Policy.Enabled || before < Threshold))
            return unchanged;

        var rows = messages.ToArray();
        if (!force)
        {
            RetireImages(rows, historical: false);
            if (Price(rows) > InputWindow)
                RetireImages(rows, historical: true);
            PruneTools(rows);
        }

        var reduced = Price(rows);
        var pruned = reduced < before ? new CompactionResult(rows, before, reduced, reduced <= InputWindow) : unchanged;
        if (!force && reduced < Threshold)
            return pruned;

        var (head, tail) = PlanCut(rows, reduced > InputWindow, keepLast);
        if (tail <= head || tail >= rows.Length)
            return pruned;
        var middle = rows[head..tail];
        if (middle.All(CompactionSummary.IsSummary))
            return pruned;

        var cost = EstimateTokens(middle);
        var available = InputWindow - (reduced - cost);
        // Decline a handoff which would grow the transcript or replace useful detail with just a frame.
        var budget = Math.Min(Policy.SummaryBudget(cost), Math.Min(cost - 1, available));
        if (budget <= CompactionSummary.FrameTokens + 8)
            return pruned;

        var callback = force || DateTimeOffset.UtcNow >= _retryAt ? _summarize : null;
        if (callback == null && _preserveHistory)
            return unchanged;
        // Optional recovery notes should leave room for a tool exchange before the next automatic trigger.
        int recoveryRoom = force ? int.MaxValue : Math.Max(0, Threshold - (reduced - cost) - CompactionSummary.FrameTokens - 64);
        var (body, fallback) = await CompactionSummary.CreateAsync(middle, budget, InputWindow, focus,
            callback, Policy.AbortOnSummaryFailure, KnownSecrets, recoveryRoom, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (callback != null && (body == null || fallback))
        {
            _preserveHistory = body == null;
            _failures++;
            _retryAt = DateTimeOffset.UtcNow.AddSeconds(_failures switch { 1 => 60, 2 => 300, _ => 900 });
        }
        else if (callback != null)
        {
            _preserveHistory = false;
            _failures = 0;
            _retryAt = default;
        }
        if (body == null)
            return unchanged;

        var afterSequence = head == 0 ? 0 : rows[head - 1].Sequence;
        var throughSequence = rows[tail - 1].Sequence;
        var role = head > 0 && rows[head - 1].Role == "user" ? "assistant" : "user";
        var summary = new ChatMessage(role, body, Sequence: throughSequence);
        ChatMessage[] projected = [.. rows.Take(head), summary, .. rows.Skip(tail)];
        if (!keepLast.HasValue) RetireImages(projected, historical: true);
        var after = Price(projected);
        if (after >= reduced)
            return pruned;
        return new CompactionResult(projected, before, after, after <= InputWindow, summary,
            afterSequence, throughSequence, fallback);
    }

    private int Price(IReadOnlyList<ChatMessage> messages) =>
        (int)Math.Min(int.MaxValue, (long)EstimateTokens(messages) + Policy.ToolTokens);

    private static bool IsDurableRange(IReadOnlyList<ChatMessage> request, CompactionResult result)
    {
        long previous = 0;
        var includesEnd = false;
        for (var i = 0; i < request.Count; i++)
        {
            var row = request[i];
            // Imported chats may have a restored policy prefix outside the durable message sequence.
            if (i == 0 && row.Sequence == 0 && row.Role is "system" or "developer")
                continue;
            if (row.Sequence <= previous)
                return false;
            if (row.Sequence == result.ThroughSequence)
                includesEnd = true;
            previous = row.Sequence;
        }
        return includesEnd && result.ThroughSequence > result.AfterSequence;
    }

    private (int Head, int Tail) PlanCut(ChatMessage[] rows, bool overflow, int? keepLast)
    {
        var prefix = 0;
        while (prefix < rows.Length && rows[prefix].Role is "system" or "developer")
            prefix++;
        if (prefix == rows.Length)
            return (prefix, prefix);

        // A manual boundary protects complete user exchanges, even when the tail alone exceeds the input limit.
        // Match roles directly so a user's quoted summary marker cannot move their message into the cut.
        if (keepLast is int remaining)
        {
            for (var index = rows.Length - 1; index >= prefix; index--)
                if (rows[index].Role == "user" && --remaining == 0)
                    return (prefix, index);
            return (prefix, prefix);
        }

        var head = Math.Min(rows.Length, prefix + Math.Min(Policy.ProtectedHead, rows.Length - prefix));
        // Fold a previous handoff into the next summary instead of stacking synthetic messages.
        var prior = Array.FindLastIndex(rows, CompactionSummary.IsSummary);
        if (prior >= prefix)
            head = Math.Min(head, prior);
        while (head < rows.Length && rows[head].Role == "tool")
            head++;

        var floor = Policy.MinimumTail(rows.Length - head - 1);
        var tail = rows.Length;
        long cost = 0;
        while (tail > head)
        {
            var next = tail - 1;
            if (next == prior || cost + TokenCounter.Message(rows[next]) > Policy.TailCeiling)
                break;
            cost += TokenCounter.Message(rows[next]);
            tail--;
        }
        if (tail == head || tail == prior + 1)
            tail = Math.Max(head + 1, rows.Length - floor);
        tail = Math.Min(rows.Length - 1, tail);

        var latestUser = Array.FindLastIndex(rows, m => m.Role == "user" && !CompactionSummary.IsSummary(m));
        var latestReply = Array.FindLastIndex(rows, m => m.Role == "assistant" &&
            !string.IsNullOrWhiteSpace(m.Content) && !CompactionSummary.IsSummary(m));
        if (latestUser >= head)
            tail = Math.Min(tail, latestUser);
        if (latestReply >= head && !overflow)
            tail = Math.Min(tail, latestReply);
        tail = StartOfGroup(rows, tail);

        // A very large old turn can sit in the protected head. On overflow, relax
        // the optional pins before sacrificing the active task or a pending batch.
        if (overflow && (tail <= head || (long)Price(rows[..head]) + EstimateTokens(rows[tail..]) +
                CompactionSummary.FrameTokens + 8 > InputWindow))
        {
            head = prefix;
            tail = StartOfGroup(rows, latestUser >= prefix ? latestUser : rows.Length - 1);
            if (latestUser >= prefix && EstimateTokens(rows[tail..]) > InputWindow - Price(rows[..head]))
            {
                head = latestUser + 1;
                tail = StartOfGroup(rows, rows.Length - 1);
            }
        }
        return (head, tail);
    }

    private static int StartOfGroup(ChatMessage[] rows, int index)
    {
        while (index > 0 && rows[index].Role == "tool")
            index--;
        return index;
    }

    // Keep every result in the unread batch. Outside it, three recent screenshot
    // rows survive routine pruning and only the newest survives a full handoff.
    private static void RetireImages(ChatMessage[] rows, bool historical)
    {
        static bool Image(ChatAttachment item) => item.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        var pending = rows.Length;
        while (pending > 0 && rows[pending - 1].Role == "tool")
            pending--;

        var userImage = false;
        var toolsSeen = 0;
        for (var i = rows.Length - 1; i >= 0; i--)
        {
            var row = rows[i];
            if (row.Attachments == null || !row.Attachments.Any(Image))
                continue;
            var staleTool = row.Role == "tool" && ++toolsSeen > (historical ? 1 : 3);
            if (i < pending && (staleTool || historical && userImage))
            {
                var retained = row.Attachments.Where(item => !Image(item)).ToArray();
                rows[i] = row with
                {
                    Attachments = retained.Length == 0 ? null : retained,
                    Content = (row.Content + "\n[Earlier image omitted to save context]").TrimStart('\n')
                };
            }
            if (row.Role == "user")
                userImage = true;
        }
    }

    private void PruneTools(ChatMessage[] rows)
    {
        var protectedStart = rows.Length;
        var tokens = 0L;
        while (protectedStart > 0 && (tokens < Policy.TailBudget ||
            rows.Length - protectedStart < Math.Min(Policy.ProtectedTail, 8)))
            tokens += TokenCounter.Message(rows[--protectedStart]);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = rows.Length - 1; i >= 0; i--)
        {
            var row = rows[i];
            if (row.Role != "tool" || row.Content.Length < 200)
                continue;
            if (!seen.Add(row.Content))
                rows[i] = row with { Content = "[Duplicate tool output — same content as a more recent call]" };
            else if (i < protectedStart && row.ToolName != "skill_view")
            {
                var excerpt = CompactionSummary.Limit(SecretRedactor.Redact(row.Content, KnownSecrets), 48);
                if (TokenCounter.Text(excerpt) < TokenCounter.Text(row.Content))
                    rows[i] = row with { Content = excerpt };
            }
        }

        // Do not elide an unread result unless the request would otherwise overflow.
        var excess = Price(rows) - InputWindow;
        for (var i = 0; i < rows.Length && excess > 0; i++)
        {
            var row = rows[i];
            if (row.Role != "tool")
                continue;
            var size = TokenCounter.Text(row.Content);
            if (size <= 64)
                continue;
            var target = Math.Max(64, size - excess - 16);
            var excerpt = CompactionSummary.Limit(SecretRedactor.Redact(row.Content, KnownSecrets), target);
            rows[i] = row with { Content = excerpt };
            excess -= size - TokenCounter.Text(excerpt);
        }
    }
}
