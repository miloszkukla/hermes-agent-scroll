using Hermes.Core;

namespace Hermes.Context;

/// <summary>Partition the same local estimate used to price compaction, without retaining its inputs.</summary>
public static class ContextEstimator
{
    private static readonly string[] Categories =
        ["system_prompt", "tool_definitions", "rules", "skills", "mcp", "subagent_definitions", "memory", "conversation"];
    private static readonly (string Id, string Label)[] MessageKinds =
    [
        ("user", "User messages"), ("assistant", "Assistant messages"), ("tool_calls", "Tool calls"),
        ("tool_results", "Tool results"), ("reasoning", "Reasoning"), ("attachments", "Attachments"),
        ("summaries", "Summaries"), ("other", "Other messages")
    ];

    public static ContextBreakdown Measure(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
        int contextWindow = 0, int outputReserve = 0, IReadOnlySet<long>? summarySequences = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var counts = new Counts();
        foreach (var tool in tools)
        {
            token.ThrowIfCancellationRequested();
            var id = tool.Name == "delegate_task" ? "subagent_definitions" :
                tool.Name.StartsWith("mcp__", StringComparison.Ordinal) ? "mcp" : "tool_definitions";
            counts.Add(id, TokenCounter.Tool(tool));
        }
        var policy = new CompactionPolicy(contextWindow, outputReserve, counts.Total);
        var summaries = 0;
        foreach (var message in messages)
        {
            token.ThrowIfCancellationRequested();
            var summary = message.Sequence > 0 && summarySequences?.Contains(message.Sequence) == true;
            if (summary) summaries++;
            if (!summary && message.Role is "system" or "developer")
                counts.Prompt(message, token);
            else
                counts.Conversation(message, summary);
        }

        return new ContextBreakdown
        {
            ContextMax = policy.ContextWindow,
            ContextUsed = counts.Total,
            EstimatedTotal = counts.Total,
            ContextPercent = Math.Round(100.0 * counts.Total / policy.ContextWindow, 1),
            OutputReserve = policy.ContextWindow - policy.InputWindow,
            InputWindow = policy.InputWindow,
            Headroom = Math.Max(0, policy.InputWindow - counts.Total),
            Threshold = policy.Threshold,
            ThresholdReached = counts.Total >= policy.Threshold,
            OverBudget = counts.Total > policy.InputWindow,
            ToolTokens = policy.ToolTokens,
            ToolCount = tools.Count,
            ActiveMessages = messages.Count,
            VisibleMessages = messages.Count - summaries,
            Compressions = summaries,
            Categories = Categories.Where(counts.Tokens.ContainsKey)
                .Select(id => ContextBreakdown.Category(id, counts.Tokens[id])!).ToArray(),
            Messages = MessageKinds.Where(kind => counts.Details.ContainsKey(kind.Id))
                .Select(kind => new ContextUsageCategory(kind.Id, kind.Label, counts.Details[kind.Id], "#55BFC8")).ToArray(),
            Skills = counts.SkillRows()
        };
    }

    private sealed class Counts
    {
        private const int SkillLimit = 128;
        private static readonly string MemoryDivider = new('═', 46);
        public int Total { get; private set; }
        public Dictionary<string, int> Tokens { get; } = [];
        public Dictionary<string, int> Details { get; } = [];
        private readonly List<ContextUsageCategory> _skills = [];
        private int _additionalSkills;

        public int Add(string id, long value)
        {
            var count = (int)Math.Min(int.MaxValue - Total, value);
            if (count > 0)
            {
                Tokens[id] = Tokens.GetValueOrDefault(id) + count;
                Total += count;
            }
            return count;
        }

        public void Conversation(ChatMessage message, bool summary)
        {
            var role = summary ? "summaries" : message.Role switch
            {
                "user" => "user",
                "assistant" => "assistant",
                "tool" => "tool_results",
                _ => "other"
            };
            Detail(role, (long)TokenCounter.MessageOverhead + TokenCounter.Text(message.Content));
            Detail("reasoning", TokenCounter.Text(message.Reasoning));
            if (message.ToolCalls != null)
                foreach (var call in message.ToolCalls) Detail("tool_calls", TokenCounter.Call(call));
            if (message.Attachments != null)
                foreach (var file in message.Attachments) Detail("attachments", TokenCounter.Attachment(file));

            void Detail(string id, long cost)
            {
                var count = Add("conversation", cost);
                if (count > 0) Details[id] = Details.GetValueOrDefault(id) + count;
            }
        }

        public void Prompt(ChatMessage message, CancellationToken token)
        {
            // The durable prompt is a single string. Recognize native section markers and never emit its text.
            Add("system_prompt", (long)TokenCounter.MessageOverhead + TokenCounter.Text(message.Reasoning));
            if (message.ToolCalls != null)
                foreach (var call in message.ToolCalls) Add("system_prompt", TokenCounter.Call(call));
            if (message.Attachments != null)
                foreach (var file in message.Attachments) Add("system_prompt", TokenCounter.Attachment(file));

            var section = "system_prompt";
            var index = false;
            long bytes = 0;
            var content = message.Content.AsSpan();
            while (!content.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var end = content.IndexOf('\n');
                var row = end < 0 ? content : content[..(end + 1)];
                var line = row.TrimEnd();
                content = content[row.Length..];
                if (line.SequenceEqual("# Project Context")) section = "rules";
                else if (line.SequenceEqual("# Skills"))
                    section = content.TrimStart().StartsWith(MemoryDivider) ? "memory" : "skills";
                else if (line.SequenceEqual("# Memory") || line.SequenceEqual(MemoryDivider) ||
                    line.StartsWith("MEMORY (your personal notes) [") || line.StartsWith("USER PROFILE (who the user is) ["))
                    section = "memory";
                else if (line.SequenceEqual("# Tool guidance") || line.StartsWith("Working directory: ") || line.StartsWith("Conversation started: "))
                    section = "system_prompt";
                else if (line.SequenceEqual(SystemPromptBuilder.SkillIndexHeader))
                {
                    section = "skills";
                    index = true;
                }
                if (section != "skills") index = false;

                // Round cumulatively. Charging a ceiling per line would inflate prompts with many short rows.
                var previous = (bytes + 3) / 4;
                bytes += TokenCounter.TextBytes(row);
                var count = Add(section, (bytes + 3) / 4 - previous);
                if (index && count > 0 && line.StartsWith("- ") && (line.Contains(" — ", StringComparison.Ordinal) ||
                    line.Length is >= 3 and <= 66 && line[2..].IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789_-") < 0))
                    AddSkill(count);
            }
        }

        private void AddSkill(int count)
        {
            var number = _skills.Count + 1;
            if (number <= SkillLimit)
                _skills.Add(new($"skill_{number}", $"Skill {number}", count, "#E4BC59"));
            else
                _additionalSkills += count;
        }

        public IReadOnlyList<ContextUsageCategory> SkillRows() => _additionalSkills == 0 ? _skills :
            [.. _skills, new("additional_skills", "Additional skills", _additionalSkills, "#E4BC59")];
    }
}
