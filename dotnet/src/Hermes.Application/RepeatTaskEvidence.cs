using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

/// <summary>Extract only a complete, successful read-only turn. Never forward a tool transcript.</summary>
internal sealed partial class RepeatTask
{
    internal const int MaxFiles = 8;
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 8 };
    private static readonly DeferredToolSchema? Read = DeferredToolSchema.Load(ToolSchemas.Read.ParametersJson);
    private static readonly DeferredToolSchema? Search = DeferredToolSchema.Load(ToolSchemas.Search.ParametersJson);

    internal static RepeatTask FromChat(TranscriptPage page, SideQuestionSnapshot snapshot, string[] secrets, CancellationToken token)
    {
        if (page.PreviewSequences.Count != 0 || page.HasNewer || page.Messages.Count < 4 ||
            page.LastSequence != snapshot.LastSequence || page.Session.Id != snapshot.Session.Id)
            throw Ineligible();
        var rows = page.Messages;
        int first = rows.Count - 1;
        while (first >= 0 && rows[first].Role != "user") first--;
        if (first < 0 || rows.Count - first < 4) throw Ineligible();
        var user = rows[first];
        var answer = rows[^1];
        if (!Plain(user, "user") || !Plain(answer, "assistant") ||
            !snapshot.Messages.Any(m => m.Sequence == user.Sequence && m.Role == "user" && m.Content.Trim() == user.Content.Trim()) ||
            !snapshot.Messages.Any(m => m.Sequence == answer.Sequence && m.Role == "assistant" && m.Content == answer.Content))
            throw Ineligible();

        var paths = new SortedSet<string>(StringComparer.Ordinal);
        HashSet<string> ids = new(StringComparer.Ordinal);
        int cursor = first + 1;
        while (cursor < rows.Count - 1)
        {
            token.ThrowIfCancellationRequested();
            var step = rows[cursor++];
            if (step is not { Role: "assistant", ToolCalls.Count: > 0, IsError: false, ToolName: null, ToolCallId: null } ||
                step.Attachments is { Count: > 0 }) throw Ineligible();
            foreach (var call in step.ToolCalls)
            {
                if (call.Name is not ("read_file" or "search_files") || string.IsNullOrWhiteSpace(call.Id) ||
                    call.Id.Length > 256 || !ids.Add(call.Id) || ids.Count > 16 || cursor >= rows.Count - 1 ||
                    call.Arguments is not { Length: > 0 and <= 4096 }) throw Ineligible();
                var result = rows[cursor++];
                if (result is not { Role: "tool", IsError: false } || result.ToolName != call.Name ||
                    result.ToolCallId != call.Id || result.Attachments is { Count: > 0 } ||
                    result.ToolCalls is { Count: > 0 } || string.IsNullOrWhiteSpace(result.Content)) throw Ineligible();
                Sources(call, result.Content, paths, token);
            }
        }
        if (paths.Count == 0 || cursor != rows.Count - 1) throw Ineligible();
        var request = user.Content.Trim();
        var report = answer.Content.Trim();
        if (Unsafe(report, secrets) || report.Contains(snapshot.Session.Workspace!, StringComparison.OrdinalIgnoreCase) ||
            report.StartsWith("[SILENT]", StringComparison.OrdinalIgnoreCase)) throw Ineligible();
        int length = Math.Min(1200, report.Length);
        if (char.IsHighSurrogate(report[length - 1])) length--;
        var task = new RepeatTask(request, paths.ToArray());
        task.Validate(secrets);
        task.Excerpt = JsonSerializer.Serialize(new
        {
            request, files = task.Files, answer = report[..length], answer_shortened = length != report.Length
        });
        return task;

        static bool Plain(ChatMessage message, string role) => message.Role == role &&
            !string.IsNullOrWhiteSpace(message.Content) && !message.IsError &&
            message.Attachments is not { Count: > 0 } && message.ToolCalls is not { Count: > 0 } &&
            message.ToolName == null && message.ToolCallId == null &&
            AttachedContext.Original(message.Content) == message.Content;
    }

    private static void Sources(ToolCall call, string result, SortedSet<string> files, CancellationToken token)
    {
        var args = JsonElement.Parse(call.Arguments, Strict);
        bool read = call.Name == "read_file";
        var schema = read ? Read : Search;
        if (schema == null || args.ValueKind != JsonValueKind.Object || schema.Validate(args, token) != null)
            throw Ineligible();
        var path = args.TryGetProperty("path", out var selected) ? selected.GetString()! : ".";
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (read)
        {
            var response = JsonElement.Parse(result, Strict);
            if (response.TryGetProperty("error", out _) || response.TryGetProperty("type", out _) ||
                !response.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String ||
                response.TryGetProperty("success", out var success) && success.ValueKind != JsonValueKind.True ||
                response.TryGetProperty("redacted", out var masked) && masked.ValueKind != JsonValueKind.False ||
                response.TryGetProperty("is_binary", out var binary) && binary.ValueKind != JsonValueKind.False)
                throw Ineligible();
            Add(path);
            return;
        }

        // A broad search can contribute only the specific files in its successful result.
        // Never replay the original pattern, scan a guessed folder or ask a model for names.
        var data = JsonElement.Parse(result, Strict);
        if (args.TryGetProperty("offset", out var offset) && offset.GetInt32() != 0 ||
            data.ValueKind != JsonValueKind.Object || data.TryGetProperty("error", out _) ||
            data.TryGetProperty("truncated", out var truncated) && truncated.ValueKind != JsonValueKind.False ||
            data.TryGetProperty("total_count_is_lower_bound", out var partial) && partial.ValueKind != JsonValueKind.False ||
            data.TryGetProperty("warning", out var warning) && warning.ValueKind != JsonValueKind.Null ||
            !data.TryGetProperty("total_count", out var count) || !count.TryGetInt32(out int total) || total < 1)
            throw Ineligible();
        int seen = 0;
        if (data.TryGetProperty("matches", out var matches))
            foreach (var row in matches.EnumerateArray()) Match(row.GetProperty("path").GetString());
        else if (data.TryGetProperty("files", out var names))
            foreach (var name in names.EnumerateArray()) Match(name.GetString());
        else if (data.TryGetProperty("counts", out var counts))
            foreach (var pair in counts.EnumerateObject()) Match(pair.Name);
        if (seen != total || data.EnumerateObject().Count(p => p.Name is "matches" or "files" or "counts") != 1)
            throw Ineligible();

        void Match(string? candidate)
        {
            var scope = path.TrimEnd('/');
            if (candidate == null || ++seen > 200 ||
                scope != "." && scope != candidate && !candidate.StartsWith(scope + "/", StringComparison.Ordinal))
                throw Ineligible();
            Add(candidate);
        }

        void Add(string name)
        {
            if (name.Length is 0 or > 240) throw Ineligible();
            files.Add(name);
            if (files.Count > MaxFiles) throw Ineligible();
        }
    }

    private static InvalidDataException Ineligible() => new(
        "Use a completed private task with only successful read_file or search_files calls and a final answer.");
}
