using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Core;

namespace Hermes.Learning;

/// <summary>One completed turn's review decision, reconstructed from its original conversation rows.</summary>
public sealed record ReviewSignals(
    int UserTurnsSinceMemoryReview,
    int ToolIterationsSinceSkillReview,
    bool MemoryReviewDue,
    bool SkillReviewDue,
    bool MemoryJoinedSkillReview,
    bool AskBeforeSkillReview,
    bool Completed,
    IReadOnlyList<string> Evidence)
{
    public bool Due => MemoryReviewDue || SkillReviewDue;
    internal const int ShortChat = 80;

    public static ReviewSignals Evaluate(IReadOnlyList<ChatMessage> history, int memoryInterval = 10,
        int skillInterval = 10, long memoryThrough = 0, long skillsThrough = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(memoryInterval);
        ArgumentOutOfRangeException.ThrowIfNegative(skillInterval);
        int userTurns = 0, iterations = 0, allUsers = 0, lastUser = -1;
        var compacted = false;
        var automatic = false;
        for (var index = 0; index < history.Count; index++)
        {
            var row = history[index];
            var sequence = Position(row, index);
            if (IsSummary(row))
            {
                compacted = true;
                continue;
            }
            if (row.Role == "user")
            {
                lastUser = index;
                automatic = StandingGoalPrompt.IsAutomatic(row.Content);
                if (UserWrote(row))
                {
                    allUsers++;
                    if (sequence > memoryThrough)
                        userTurns++;
                }
                continue;
            }
            if (automatic || row.Role != "assistant" || row.ToolCalls is not { Count: > 0 } calls)
                continue;
            // A batch is one model iteration regardless of how many calls were issued.
            if (sequence > skillsThrough)
                iterations++;
            foreach (var call in calls)
            {
                var name = ReviewEvidence.ToolName(call.Name);
                if (name == "memory" && sequence > memoryThrough)
                    userTurns = 0;
                if (name == "skill_manage" && sequence > skillsThrough)
                    iterations = 0;
            }
        }

        var completed = lastUser >= 0 && UserWrote(history[lastUser]) &&
            history[^1] is { Role: "assistant", IsError: false, ToolCalls: not { Count: > 0 } } final &&
            !string.IsNullOrWhiteSpace(final.Content) && !IsSummary(final);
        var shortChat = history.Count <= ShortChat;
        var evidence = lastUser >= 0 && UserWrote(history[lastUser])
            ? ReviewEvidence.Identify(history, lastUser, shortChat) : [];
        var memory = completed && memoryInterval > 0 && userTurns >= memoryInterval;
        var skills = false;
        var ask = false;
        if (completed && skillInterval > 0 && iterations > 0)
        {
            if (iterations >= skillInterval * (shortChat ? 1L : 4L))
                skills = true;
            else if (shortChat || iterations >= skillInterval)
            {
                skills = evidence.Length > 0;
                if (!skills && shortChat && 2L * iterations >= skillInterval && allUsers > 1)
                    skills = ask = true;
            }
        }

        // A combined early review does not delay memory's own full interval.
        var joined = skills && shortChat && !compacted && allUsers < memoryInterval &&
            Position(history[^1], history.Count - 1) > memoryThrough;
        return new(userTurns, iterations, memory || joined, skills, joined, ask, completed, Array.AsReadOnly(evidence));
    }

    internal static long Position(ChatMessage row, int index) => row.Sequence > 0 ? row.Sequence : index + 1L;

    internal static bool IsSummary(ChatMessage row) =>
        row.Content.StartsWith("[CONTEXT COMPACTION", StringComparison.OrdinalIgnoreCase) ||
        row.Content.StartsWith("[CONTEXT SUMMARY", StringComparison.OrdinalIgnoreCase);

    internal static bool UserWrote(ChatMessage row) => row.Role == "user" && !row.IsError && !IsSummary(row) &&
        (!string.IsNullOrWhiteSpace(AttachedContext.Original(row.Content)) || row.Attachments is { Count: > 0 }) &&
        !StandingGoalPrompt.IsAutomatic(row.Content);
}

internal static class ReviewEvidence
{
    private static readonly Regex PatchPath = new(@"^\*\*\*\s*(?:Update|Add)\s+File:\s*(.+)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Writes = new(
        """(?<![<>=-])>{1,2}(?![=&>]|\s*/dev/null|\s*-?\d+(?:\.\d+)?(?![\w./-]))|['"][wa]b?['"]|(?<!stdout)(?<!stderr)\.write|write_|dump\(|\btee\b|\bsed\s+(?:-\w+\s+)*(?:-\w*i|--in-place)|\bcp\b|\bmv\b|\bto_(?:csv|excel|feather|html|json|latex|markdown|parquet|pickle|sql|string|xml|yaml)\(""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex FileName = new(@"(?:^|[\s/\\'""(=])([\w-][\w.-]*\.[A-Za-z]\w{0,5})\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string ToolName(string name)
    {
        const string prefix = "mcp.hermes-tools.";
        name = name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name;
        return name switch { "exec_command" => "terminal", "apply_patch" => "patch", _ => name };
    }

    internal static string[] Identify(IReadOnlyList<ChatMessage> history, int start, bool code)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var current = new HashSet<string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);
        var loaded = false;
        for (var i = start; i < history.Count; i++)
        {
            var row = history[i];
            if (row.Role == "assistant" && row.ToolCalls != null)
            {
                foreach (var call in row.ToolCalls)
                {
                    var name = ToolName(call.Name);
                    names[call.Id] = name;
                    loaded |= name == "skill_view";
                    WrittenFiles(call, code, current);
                }
            }
            if (row.Role != "tool" || !names.TryGetValue(row.ToolCallId ?? "", out var tool) ||
                tool is "skill_view" or "skill_manage" or "skills_list" or "memory")
                continue;
            if (Failed(row))
            {
                failures[tool] = failures.GetValueOrDefault(tool) + 1;
                if (loaded)
                    found.Add("skill_trouble");
            }
            else if (failures.GetValueOrDefault(tool) >= 2)
                found.Add("recovery");
        }

        if (current.Count != 0)
        {
            var prior = new HashSet<string>(StringComparer.Ordinal);
            for (var i = start - 1; i >= 0; i--)
            {
                if (history[i] is not { Role: "assistant", ToolCalls: { } calls })
                    continue;
                prior.Clear();
                foreach (var call in calls)
                    WrittenFiles(call, code, prior);
                if (!prior.Overlaps(current))
                    continue;
                found.Add("redo");
                break;
            }
        }
        return found.Order(StringComparer.Ordinal).ToArray();
    }

    private static void WrittenFiles(ToolCall call, bool code, HashSet<string> output)
    {
        var name = ToolName(call.Name);
        if (name is not ("write_file" or "patch") && !(code && name is "terminal" or "execute_code"))
            return;
        if (call.Arguments.Length > 131_072)
            return;
        try
        {
            using var data = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 16 });
            var args = data.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return;
            static string Field(JsonElement value, string key) =>
                value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) &&
                item.ValueKind == JsonValueKind.String ? item.GetString()! : "";
            void AddPath(string path)
            {
                var tail = Path.GetFileName(path.Trim().Replace('\\', '/'));
                if (!string.IsNullOrEmpty(tail))
                    output.Add(tail);
            }

            if (name is "write_file" or "patch")
            {
                AddPath(Field(args, "path"));
                AddPath(Field(args, "file_path"));
                if (args.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
                    foreach (var item in changes.EnumerateArray())
                        AddPath(Field(item, "path"));
                foreach (Match match in PatchPath.Matches(Field(args, "patch")))
                    AddPath(match.Groups[1].Value);
                return;
            }

            var source = Field(args, name == "terminal" ? "command" : "code");
            source = source[..Math.Min(20_000, source.Length)];
            foreach (var line in name == "terminal" ? source.Split('\n') : [source])
            {
                if (!Writes.IsMatch(line))
                    continue;
                foreach (Match match in FileName.Matches(line))
                    output.Add(match.Groups[1].Value);
            }
        }
        catch (Exception ex) when (ex is JsonException or RegexMatchTimeoutException or InvalidOperationException)
        {
            // Imported tool arguments are untrusted evidence. A malformed record is not a reason to run a review.
        }
    }

    private static bool Failed(ChatMessage row)
    {
        if (row.IsError || row.Content.StartsWith("apply_patch status=failed", StringComparison.Ordinal) ||
            row.Content.StartsWith("[error] ", StringComparison.Ordinal))
            return true;
        if (row.Content.Length > 131_072 || !row.Content.AsSpan().TrimStart().StartsWith("{"))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(row.Content, new JsonDocumentOptions { MaxDepth = 16 });
            var item = doc.RootElement;
            return item.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False ||
                item.TryGetProperty("exit_code", out var exit) && exit.ValueKind == JsonValueKind.Number &&
                    exit.TryGetInt32(out var code) && code != 0 ||
                item.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False) &&
                    (error.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(error.GetString()));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
