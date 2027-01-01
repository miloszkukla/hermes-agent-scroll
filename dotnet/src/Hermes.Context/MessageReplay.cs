using Hermes.Core;

namespace Hermes.Context;

internal static class MessageReplay
{
    // A restart can leave an assistant tool batch only partly recorded. Never
    // manufacture success, repeat the action, or expose an unpaired tool row.
    public static IReadOnlyList<ChatMessage> Repair(IReadOnlyList<ChatMessage> messages)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var replay = new List<ChatMessage>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var row = messages[i];
            if (row.Role == "tool")
                continue;
            if (row.Role != "assistant" || row.ToolCalls is not { Count: > 0 } calls)
            {
                if (row.Role != "assistant" || !string.IsNullOrWhiteSpace(row.Content) || row.Attachments is { Count: > 0 })
                    replay.Add(row);
                continue;
            }

            var start = i;
            var results = new List<ChatMessage>();
            while (i + 1 < messages.Count && messages[i + 1].Role == "tool")
                results.Add(messages[++i]);

            var ordered = new List<ChatMessage>(calls.Count);
            var fixedCalls = new List<ToolCall>(calls.Count);
            foreach (var call in calls)
            {
                var id = call.Id;
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                {
                    id = $"replay_{start}_{fixedCalls.Count}";
                    while (!ids.Add(id))
                        id += "_";
                }
                fixedCalls.Add(id == call.Id ? call : call with { Id = id });
                var index = results.FindIndex(r => r.ToolCallId == call.Id &&
                    (string.IsNullOrEmpty(r.ToolName) || r.ToolName == call.Name));
                if (index < 0 && calls.Count == 1 && results.Count == 1 && string.IsNullOrEmpty(results[0].ToolCallId)
                    && (string.IsNullOrEmpty(results[0].ToolName) || results[0].ToolName == call.Name))
                    index = 0;
                if (index >= 0)
                {
                    var answer = results[index];
                    ordered.Add(id == answer.ToolCallId ? answer : answer with { ToolCallId = id });
                    results.RemoveAt(index);
                }
                else
                {
                    ordered.Add(new ChatMessage("tool",
                        "No result was recorded before the session stopped. The outcome is unknown. Verify any side effects before retrying.",
                        ToolCallId: id, ToolName: call.Name, IsError: true));
                }
            }

            replay.Add(fixedCalls.SequenceEqual(calls) ? row : row with { ToolCalls = fixedCalls });
            replay.AddRange(ordered);
        }
        return replay;
    }

    // Only the wire projection folds consecutive rows. Durable rows keep their identities.
    public static IReadOnlyList<ChatMessage> Alternate(IReadOnlyList<ChatMessage> messages)
    {
        var output = new List<ChatMessage>(messages.Count);
        foreach (var row in messages)
        {
            if (output.Count == 0 || row.Role is not ("user" or "assistant") || output[^1].Role != row.Role)
            {
                output.Add(row);
                continue;
            }

            var previous = output[^1];
            output[^1] = row with
            {
                Content = string.IsNullOrEmpty(row.Content) ? previous.Content : previous.Content + "\n\n" + row.Content,
                Attachments = previous.Attachments == null ? row.Attachments : [.. previous.Attachments, .. row.Attachments ?? []],
                IsError = row.IsError || previous.IsError
            };
        }
        return output;
    }
}
