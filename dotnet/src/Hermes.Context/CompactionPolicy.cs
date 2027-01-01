using System.Text;
using Hermes.Core;

namespace Hermes.Context;

/// <summary>Limits frozen when a model route is selected. Thresholds mirror agent/compaction/policy.py.</summary>
public sealed record CompactionPolicy
{
    public int ContextWindow { get; }
    public int InputWindow { get; }
    public int Threshold { get; }
    public int TailBudget { get; }
    public int ProtectedHead { get; }
    public int ProtectedTail { get; }
    public int ToolTokens { get; }
    public bool AbortOnSummaryFailure { get; init; }
    public bool Enabled { get; init; } = true;

    public CompactionPolicy(int contextWindow = 0, int outputReserve = 0, int toolTokens = 0,
        double ratio = 0.5, int thresholdTokens = 0, int protectedHead = 3, int protectedTail = 20)
    {
        ContextWindow = contextWindow > 0 ? contextWindow : 256_000;
        InputWindow = outputReserve > 0 && outputReserve < ContextWindow ? ContextWindow - outputReserve : ContextWindow;
        ToolTokens = Math.Max(0, toolTokens);
        ProtectedHead = Math.Max(0, protectedHead);
        ProtectedTail = Math.Max(1, protectedTail);
        if (!double.IsFinite(ratio) || ratio is < 0.01 or > 1)
            ratio = 0.5;
        if (ContextWindow < 512_000)
            ratio = Math.Max(ratio, 0.75);

        var percentage = (int)(InputWindow * ratio);
        var cap = (int)(InputWindow * 0.85);
        var trigger = Math.Max(percentage, Math.Min(64_000, cap));
        if (trigger >= InputWindow)
            trigger = Math.Max(1, Math.Min(cap, InputWindow - 1));
        Threshold = Math.Max(1, thresholdTokens > 0 ? Math.Min(trigger, thresholdTokens) : trigger);
        var nominal = Math.Min(25_000, ContextWindow / 40);
        var half = Threshold / 2;
        TailBudget = Math.Max(Math.Min(10_000, half), Threshold <= 2000 ? nominal : Math.Min(nominal, half));
    }

    internal int TailCeiling
    {
        get
        {
            var soft = Math.Max(TailBudget, Math.Min(TailBudget * 3 / 2, ContextWindow / 5));
            return Threshold <= 2_000 ? soft : Math.Min(soft, Threshold / 2);
        }
    }

    public int SummaryBudget(int tokens) => Math.Max(2_000, Math.Min(tokens / 5, Math.Min(ContextWindow / 20, 10_000)));

    internal int MinimumTail(int available)
    {
        if (available <= 1)
            return 0;
        var floor = Math.Clamp(ProtectedTail, 3, 8);
        return Math.Min(available, Math.Min(floor, Math.Max(3, available - 2)));
    }
}

internal static class TokenCounter
{
    private const int ImageTokens = 1_500;
    internal const int MessageOverhead = 10;

    // Match Hermes's rough estimator. One token per CJK character and one per four
    // UTF-8 bytes elsewhere. Binary image payloads do not count as base64 text.
    public static int Text(ReadOnlySpan<char> text) => (int)((TextBytes(text) + 3) / 4);

    internal static long TextBytes(ReadOnlySpan<char> text)
    {
        if (Ascii.IsValid(text))
            return text.Length;

        long bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Value is >= 0x1100 and <= 0x11ff or >= 0x2e80 and <= 0x9fff
                or >= 0xa960 and <= 0xa97f or >= 0xac00 and <= 0xd7af
                or >= 0xf900 and <= 0xfaff or >= 0xff00 and <= 0xffef
                ? 4 : rune.Utf8SequenceLength;
        }
        return bytes;
    }

    internal static long Call(ToolCall call) => 16L + Text(call.Id) + Text(call.Name) + Text(call.Arguments);
    internal static int Attachment(ChatAttachment file) =>
        file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? ImageTokens : Text(file.DataBase64);
    internal static long Tool(ToolDefinition tool) =>
        16L + Text(tool.Name) + Text(tool.Description) + Text(tool.ParametersJson);

    public static int Message(ChatMessage message)
    {
        long tokens = (long)MessageOverhead + Text(message.Content) + Text(message.Reasoning);
        if (message.ToolCalls is not null)
        {
            foreach (var call in message.ToolCalls)
                tokens += Call(call);
        }
        if (message.Attachments is not null)
        {
            foreach (var file in message.Attachments)
                tokens += Attachment(file);
        }
        return (int)Math.Min(int.MaxValue, tokens);
    }

    public static int Messages(IEnumerable<ChatMessage> messages) =>
        (int)Math.Min(int.MaxValue, messages.Sum(m => (long)Message(m)));

    public static int Tools(IEnumerable<ToolDefinition> tools) =>
        (int)Math.Min(int.MaxValue, tools.Sum(Tool));
}
