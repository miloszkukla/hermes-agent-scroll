using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

/// <summary>Per-turn progress checks. Warnings are transient so a stored tool receipt remains verbatim.</summary>
internal sealed class ToolLoopGuard
{
    private const int Attempts = 5;
    private const int MaxCycle = 4;
    private const int Repeats = 3;
    private const int MaxCalls = 50;

    internal readonly record struct Key(string Name, string Arguments, string? Action = null)
    {
        internal bool Poller => Name == "process_manage" || Name.EndsWith("_poll", StringComparison.Ordinal) ||
            Name.EndsWith("_get_result", StringComparison.Ordinal);

        internal bool Read => Name is "read_file" or "search_files" or "web_search" or "web_extract" or
            "session_search" or "skill_view" or "skills_list" or "browser_snapshot" or "browser_console" or
            "browser_get_images" or "tool_search" or "tool_describe" || BoardRead(Name);

        private static bool BoardRead(string name) => name is "kanban_list" or "kanban_show";
        private static bool BoardMutation(string name) => name is "kanban_assign" or "kanban_block" or "kanban_comment" or
            "kanban_complete" or "kanban_create" or "kanban_link" or "kanban_request_changes" or "kanban_request_review" or
            "kanban_transition" or "kanban_unblock" or "kanban_unlink";

        internal bool Mutation => BoardMutation(Name) || Name is ("write_file" or "patch" or "delegate_task" or "send_message" or
            "cronjob_manage" or "memory" or "skill_manage" or "todo" or "todo_list" or "kanban") &&
            Action is not ("list" or "get" or "status" or "read" or "show" or "search" or "wait" or "poll");

        // A provider can change property order or whitespace when repeating a call.
        internal static Key From(ToolCall call, JsonElement arguments)
        {
            string name = call.Name;
            // Keep the original call for authorization, dispatch and receipts. Only progress checks use this identity.
            if (ToolCallEnvelope.TryUnwrap(call, out var inner) && (BoardRead(inner.Name) || BoardMutation(inner.Name) ||
                inner.Name.StartsWith("mcp__", StringComparison.Ordinal) && inner.Name.Length > "mcp__".Length))
            {
                name = inner.Name;
                arguments = JsonElement.Parse(inner.Arguments);
            }
            string? action = arguments.TryGetProperty("action", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim().ToLowerInvariant() : null;
            return new(name, JsonSerializer.Serialize(Stable(arguments)), action);
        }

        private static object Stable(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(p => p.Name, p => Stable(p.Value), StringComparer.Ordinal),
            JsonValueKind.Array => value.EnumerateArray().Select(Stable).ToArray(),
            _ => value
        };
    }

    private readonly Dictionary<Key, int> _failures = [];
    private readonly Dictionary<Key, (string Id, string Text, int Count)> _reads = [];
    private readonly List<(Key Key, string Text, bool Failed)> _recent = [];
    private readonly Dictionary<string, string> _hints = [];
    private int _searches;
    private int _delegations;

    internal IReadOnlyList<ChatMessage> Prepare(IReadOnlyList<ChatMessage> messages)
    {
        if (_hints.Count == 0)
            return messages;
        var request = messages.Select(m => m.Role == "tool" && m.ToolCallId != null &&
            _hints.TryGetValue(m.ToolCallId, out var hint) ? m with { Content = m.Content + "\n[Hermes] " + hint } : m).ToArray();
        _hints.Clear();
        return request;
    }

    internal ToolResult? Before(Key key, IReadOnlyList<ChatMessage> messages)
    {
        if (_failures.GetValueOrDefault(key) >= Attempts)
            return Refuse("The same call has failed five times. Change the arguments or use a different approach.");
        if (_reads.TryGetValue(key, out var previous) && previous.Count >= Attempts)
        {
            // Compaction can remove or clip the body. Permit a fresh read in that case.
            if (messages.Any(m => m.Role == "tool" && m.ToolCallId == previous.Id &&
                m.Content.StartsWith(previous.Text, StringComparison.Ordinal)))
                return Refuse("This read returned the same result five times. Use the existing result or change the request.");
            _reads.Remove(key);
        }
        if (key.Mutation && _recent.Count >= Attempts && _recent[^1].Key == key &&
            !_recent[^1].Failed && _recent.TakeLast(Attempts).All(entry => entry == _recent[^1]))
            return Refuse("This action already succeeded five times. Verify its effect before continuing.");
        if (key.Name == "web_search" && ++_searches > MaxCalls)
            return Refuse("The turn has reached its limit of 50 web searches.");
        if (key.Name == "delegate_task" && key.Action is (null or "spawn" or "start") && ++_delegations > MaxCalls)
            return Refuse("The turn has reached its limit of 50 delegations.");
        return null;
    }

    private static ToolResult Refuse(string reason) =>
        new(JsonSerializer.Serialize(new { executed = false, guardrail = true, error = reason }), true);

    internal void Record(Key key, string id, ToolResult result)
    {
        if (result.IsError)
        {
            _reads.Remove(key);
            int count = _failures[key] = _failures.GetValueOrDefault(key) + 1;
            if (count >= 2)
                _hints[id] = "This call has already failed. Inspect the error and change course.";
        }
        else
        {
            _failures.Remove(key);
            if (key.Mutation || key.Name is "terminal" or "execute_code" or "process_manage")
            {
                _reads.Clear();
                _failures.Clear();
            }
            if (key.Read && result.Attachments is not { Count: > 0 })
            {
                int count = _reads.TryGetValue(key, out var prev) && prev.Text == result.Content ? prev.Count + 1 : 1;
                _reads[key] = (id, result.Content, count);
                if (count >= 2)
                    _hints[id] = "This read returned identical data. Use the existing result or change the query.";
            }
        }

        if (result.Attachments is { Count: > 0 })
        {
            _recent.Clear();
            return;
        }
        _recent.Add((key, result.Content, result.IsError));
        if (_recent.Count > MaxCycle * Repeats)
            _recent.RemoveAt(0);
        for (int period = 1; period <= MaxCycle && period * Repeats <= _recent.Count; period++)
        {
            int start = _recent.Count - period * Repeats;
            if (_recent.TakeLast(period).All(entry => entry.Key.Poller))
                continue;
            if (!_recent.Skip(start).Take(period * (Repeats - 1)).SequenceEqual(_recent.Skip(start + period)))
                continue;
            _hints[id] = period == 1
                ? "This identical call has produced the same result three or more times. Choose a different approach."
                : $"The same cycle of {period} calls has repeated three times with identical results. Change course.";
            break;
        }
    }
}
