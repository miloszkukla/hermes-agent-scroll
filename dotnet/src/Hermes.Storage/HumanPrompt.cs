using System.Text;
using Hermes.Context;

namespace Hermes.Storage;

/// <summary>Recognize user-role frames that main's older exports can leave in display history.</summary>
internal static class HumanPrompt
{
    private const string Summary = "[CONTEXT COMPACTION — REFERENCE ONLY]";
    private const string Legacy = "[CONTEXT SUMMARY]:";
    private const string Prior = "[PRIOR CONTEXT — for reference only; not a new message]";
    private const string Merged = "[END OF PRIOR CONTEXT — COMPACTION SUMMARY BELOW]";
    private const string End = "--- END OF CONTEXT SUMMARY — respond to the message below, not the summary above ---";

    private static bool Handoff(ReadOnlySpan<char> value) =>
        value.StartsWith(Legacy, StringComparison.Ordinal) || value.SequenceEqual(Summary) ||
        value.StartsWith(Summary + " Earlier turns ", StringComparison.Ordinal) ||
        value.StartsWith(Summary + "\n", StringComparison.Ordinal) || value.StartsWith(Summary + "\r\n", StringComparison.Ordinal);

    // Legacy wrappers may contain a very long handoff or a very long question. Scan for complete
    // markers with overlap, retaining only enough human text for classification and a preview.
    internal static string? Opening(Stream stream, string prefix, bool attachments, CancellationToken token)
    {
        var start = prefix.AsSpan().TrimStart();
        bool prior = start.StartsWith(Prior, StringComparison.Ordinal);
        if (!prior && !Handoff(start)) return Text(prefix, attachments);

        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        string marker = prior ? "\n" + Merged : "\n" + End;
        Span<char> buffer = stackalloc char[8192];
        const int overlap = 2048;
        int kept = 0;
        string? fallback = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = kept + reader.ReadBlock(buffer[kept..]);
            bool done = count < buffer.Length;
            var text = buffer[..count];
            int offset = 0;
            while (text[offset..].IndexOf(marker, StringComparison.Ordinal) is >= 0 and var at)
            {
                at += offset;
                if (!done && at >= count - overlap) break;
                offset = at + marker.Length;
                var after = text[offset..];
                if (prior)
                {
                    if (!Handoff(after.TrimStart())) continue;
                    var ask = start[Prior.Length..];
                    if (ask.IndexOf(marker, StringComparison.Ordinal) is >= 0 and var end) ask = ask[..end];
                    return Accept(ask.Trim().ToString(), false);
                }
                if (BlankLineBefore(text[..at])) return Accept(after.TrimStart().ToString(), false);
                if (fallback == null && BlankLineAfter(after)) fallback = after.TrimStart().ToString();
            }
            if (done) return Accept(fallback, false);
            kept = overlap + 2;
            text[^kept..].CopyTo(buffer);
        }
    }

    private static bool BlankLineBefore(ReadOnlySpan<char> text) =>
        text.EndsWith("\n", StringComparison.Ordinal) || text.EndsWith("\n\r", StringComparison.Ordinal);

    private static bool BlankLineAfter(ReadOnlySpan<char> text) =>
        text.StartsWith("\n\n", StringComparison.Ordinal) || text.StartsWith("\r\n\r\n", StringComparison.Ordinal);

    // Only the writer's paragraph boundaries count. A quoted delimiter in the middle of prose
    // must not turn a handoff into a new request or cut a person's question short.
    private static string? SplitCarrier(string value)
    {
        var text = value.AsSpan().TrimStart();
        if (text.StartsWith(Prior, StringComparison.Ordinal))
        {
            for (int i = 0; (i = value.IndexOf("\n" + Merged, i, StringComparison.Ordinal)) >= 0; i++)
            {
                if (!Handoff(value.AsSpan(i + 1 + Merged.Length).TrimStart())) continue;
                return value.AsSpan(0, i).TrimStart()[Prior.Length..].Trim().ToString();
            }
            return null;
        }
        if (!Handoff(text)) return value;
        int fallback = -1;
        for (int i = 0; (i = value.IndexOf("\n" + End, i, StringComparison.Ordinal)) >= 0; i++)
        {
            int after = i + 1 + End.Length;
            var preceding = value.AsSpan(0, i);
            var remaining = value.AsSpan(after);
            if (BlankLineBefore(preceding))
                return remaining.TrimStart().ToString();
            if (fallback < 0 && BlankLineAfter(remaining)) fallback = after;
        }
        return fallback < 0 ? null : value.AsSpan(fallback).TrimStart().ToString();
    }

    internal static string? Text(string content, bool attachments)
    {
        string? value = SplitCarrier(content);
        return Accept(value, attachments && ReferenceEquals(value, content));
    }

    private static string? Accept(string? value, bool attachments)
    {
        if (value == null || StandingGoalPrompt.IsAutomatic(value)) return null;
        var text = value.AsSpan().Trim();
        if (text.IsEmpty) return attachments ? value : null;
        if (text.Length > 1 && text[0] == '[' && char.IsAsciiDigit(text[1]) &&
            text.IndexOf(']') is > 0 and < 100 and var end)
            text = text[(end + 1)..].TrimStart();

        if (text.StartsWith("[IMPORTANT: Background process ", StringComparison.Ordinal) ||
            text.StartsWith("[IMPORTANT: Shell hook wake.", StringComparison.Ordinal) ||
            text.StartsWith("[System: The active model for this chat has changed to ", StringComparison.Ordinal) ||
            text.StartsWith("[System note: the language server reported problems in files you edited this turn,", StringComparison.Ordinal) ||
            text.StartsWith("[Your active task list was preserved across context compression]\n", StringComparison.Ordinal) ||
            text.StartsWith("[STILL IN PROGRESS — this is the active request, restated after the compaction boundary", StringComparison.Ordinal) ||
            text.StartsWith("Cronjob Response: ", StringComparison.Ordinal) ||
            text.StartsWith("[System: Your previous tool call ", StringComparison.Ordinal) ||
            text.SequenceEqual("Continue from the compressed conversation context above. This marker exists because no human user turn was available.") ||
            text.SequenceEqual("Continue from the compressed conversation context above. This marker exists because the compacted transcript contained no preserved user turn.") ||
            text.SequenceEqual("You've reached the maximum number of tool-calling iterations allowed. Please provide a final response summarizing what you've found and accomplished so far, without calling any more tools.") ||
            text.SequenceEqual("[Message withheld: a pre_llm_call policy hook blocked it.]"))
            return null;
        if ((text.StartsWith("[System: Your previous response was truncated", StringComparison.Ordinal) ||
             text.StartsWith("[System: The previous response was cut off", StringComparison.Ordinal)) &&
            !text[1..].TrimEnd(']').ContainsAny('[', ']')) return null;
        return value;
    }
}
