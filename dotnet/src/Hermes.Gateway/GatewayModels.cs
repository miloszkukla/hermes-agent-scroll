using System.Collections.Frozen;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Gateway;

/// <summary>A picker entry from the connection's profile. Id is the resumable session ID.</summary>
public sealed record GatewaySession(string Id, string Title, string? Model, string? Cwd,
    DateTimeOffset LastActiveAt, bool IsRunning, int MessageCount, bool IsPinned, string? Source, string? Preview)
{
    public bool Unread { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public string? LastReply { get; init; }
    public string? GitBranch { get; init; }
    public string? Workspace { get; init; }
}

public sealed record GatewaySnapshot(string Id, string Title, string? Model, string? Cwd,
    IReadOnlyList<ChatMessage> Messages, IReadOnlyList<GatewayPrompt> Prompts, bool IsRunning,
    long Revision, long ExecutionGeneration, long LastSequence, string ReplayEpoch, string SubscriptionId,
    IReadOnlyList<GatewayPending> Pending, JsonElement Info)
{
    public bool QueueHeld { get; init; }
    public bool Rewound { get; init; }
    public bool? NamedCreated { get; init; }
    public GatewayTodoState? TodoState { get; init; }
    public IReadOnlyDictionary<long, string> SubmissionIds { get; init; } = new Dictionary<long, string>();
    public GatewayTranscriptCursor? OlderCursor { get; init; }
    public IReadOnlySet<long> PreviewSequences { get; init; } = FrozenSet<long>.Empty;
    public IReadOnlySet<long> InterruptedSequences { get; init; } = FrozenSet<long>.Empty;
    public string? PartialAssistant { get; init; }
}

public sealed record GatewayPending(string AdmissionId, string InputId, string Text, string Status)
{
    public bool Steering { get; init; }
    public IReadOnlyList<string> Controls { get; init; } = [];
    public long? ExecutionGeneration { get; init; }
    public int? AttachmentCount { get; init; }

    public GatewayReceipt AsReceipt(string sessionId) =>
        new(sessionId, InputId, AdmissionId, Status, null, ExecutionGeneration);
}

/// <summary>SubmissionId is the caller's idempotency key. AdmissionId is assigned by the owner.</summary>
public sealed record GatewayReceipt(string SessionId, string SubmissionId, string AdmissionId,
    string Status, string? Outcome, long? ExecutionGeneration)
{
    public string? SteerEvidence { get; init; }
}

/// <summary>A submission may already be running. Reconcile this ID before any explicit retry.</summary>
public sealed class GatewaySubmissionException : IOException
{
    internal GatewaySubmissionException(string sessionId, string submissionId, Exception cause)
        : base("No submission receipt arrived. Resume the chat before sending again.", cause)
    {
        SessionId = sessionId;
        SubmissionId = submissionId;
    }

    public string SessionId { get; }
    public string SubmissionId { get; }
}

public sealed record GatewayPrompt(string Id, string SessionId, string Kind, string Text,
    IReadOnlyList<string> Choices, long ExecutionGeneration, JsonElement Payload, bool IsServerRequest = false);

public sealed record GatewayEvent(string Type, string? SessionId, string Text, JsonElement Payload,
    GatewayPrompt? Prompt = null, string? ReceiptId = null, long? Sequence = null, long? ExecutionGeneration = null,
    string? ReplayEpoch = null, bool Replayed = false, GatewaySnapshot? Snapshot = null)
{
    public IReadOnlyList<GatewayPending>? Pending { get; init; }
    public bool? QueueHeld { get; init; }
    public GatewayTodoState? TodoState { get; init; }
    public GatewayControlSnapshot? Control { get; init; }
    public GatewaySubagentEvent? Subagent { get; init; }
    public long? InterruptedSequence { get; init; }
    public bool IsQueueSettlement => Type == "message.complete" &&
        Payload.String("outcome") is "cancelled" or "steered" && ExecutionGeneration == null;
}

/// <summary>An explicit refusal from the gateway. Transport failures have an uncertain outcome.</summary>
public sealed class GatewayRpcException : Exception
{
    internal GatewayRpcException(JsonElement error)
        : base(Reason(error.String("message")) ?? Reason(error.Get("data").String("reason")) ?? "request_failed")
    {
        Code = error.Long("code");
        Refusal = Message == "outcome_unknown" ? Message : Reason(error.Get("data").String("reason")) ?? Reason(error.String("message"));
    }

    public long? Code { get; }
    internal string? Refusal { get; }

    internal static string? Reason(string? value) =>
        value is { Length: > 0 and <= 80 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? value : null;
}

internal static class GatewayJson
{
    public static JsonElement Get(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;

    public static string? String(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;

    public static string Require(this JsonElement value, string name) =>
        value.String(name) is { Length: > 0 } item ? item : throw new InvalidDataException($"Missing gateway field {name}.");

    public static long? Long(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.Number } item && item.TryGetInt64(out var number) ? number : null;

    public static long Number(this JsonElement value, string name) =>
        value.Long(name) is >= 0 and { } number ? number : throw new InvalidDataException($"Invalid gateway field {name}.");

    public static bool Flag(this JsonElement value, string name) => value.Get(name).ValueKind == JsonValueKind.True;

    public static IEnumerable<JsonElement> Items(this JsonElement value, string name) =>
        value.Get(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    public static string[] Strings(this JsonElement value, string name) =>
        value.Items(name).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();

    public static DateTimeOffset? Time(this JsonElement value, string name)
    {
        if (value.Get(name) is { ValueKind: JsonValueKind.Number } item && item.TryGetDouble(out var seconds) &&
            seconds is >= -62135596800 and < 253402300800)
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
        return null;
    }

    public static string Text(this JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.String => item.GetString()!,
        JsonValueKind.Array => string.Join("\n", item.EnumerateArray().Select(part =>
            part.String("text") ?? (part.String("type") is "image_url" or "image" ? "[image]" : part.Text()))),
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => item.GetRawText()
    };

    public static GatewaySession Session(JsonElement row)
    {
        var title = row.String("title");
        var preview = row.String("preview");
        if (string.IsNullOrWhiteSpace(title))
            title = string.IsNullOrWhiteSpace(preview) ? "Untitled chat" : preview;
        return new GatewaySession(row.Require("session_id"), title, row.String("model"), row.String("cwd"),
            row.Time("last_active_at") ?? row.Time("started_at") ?? DateTimeOffset.UnixEpoch, row.Flag("running"),
            checked((int)row.Number("message_count")), row.Flag("pinned"), row.String("source"), preview)
        {
            Unread = row.Flag("unread"), LastReadAt = row.Time("last_read_at"), LastReply = row.String("last_reply"),
            GitBranch = row.String("git_branch"), Workspace = row.String("workspace")
        };
    }

    public static ChatMessage Message(JsonElement row)
    {
        var calls = row.Items("tool_calls").Select(call =>
        {
            var function = call.Get("function");
            return new ToolCall(call.String("id") ?? "", function.String("name") ?? call.String("name") ?? "",
                function.Get("arguments").Text());
        }).ToArray();
        var content = row.String("display_content") ?? row.String("text") ?? row.Get("content").Text();
        return new ChatMessage(row.Require("role"), content, calls.Length == 0 ? null : calls,
            row.String("tool_call_id"), row.String("name") ?? row.String("tool_name"), row.Flag("is_error"),
            row.Long("row_id") ?? 0, row.Time("timestamp"), Reasoning: row.String("reasoning"));
    }

    public static bool Visible(JsonElement row) => row.String("display_kind") != "hidden" &&
        row.Get("display_metadata").String("presentation") != "hidden" && !row.Get("display_metadata").Flag("model_only");

    internal static GatewayPending[] Pending(JsonElement value) =>
        value.Items("pending").Where(Visible).Select(item => new GatewayPending(item.Require("admission_id"),
            item.Require("input_id"), item.String("text") ?? "", item.Require("status"))
        {
            Steering = item.Flag("steering"), Controls = item.Strings("controls"),
            ExecutionGeneration = item.Long("execution_generation"),
            AttachmentCount = item.Long("attachment_count") is >= 0 and <= int.MaxValue and { } n ? (int)n : null
        }).ToArray();

    public static void ReadSubmission(JsonElement row, Dictionary<long, string> ids, HashSet<long>? interrupted)
    {
        if (row.String("role") != "user" || row.Long("row_id") is not { } sequence) return;
        if (sequence > 0 && row.Flag("interrupted")) interrupted?.Add(sequence);
        if (row.Get("display_metadata").String("submission_id") is { Length: > 0 } submission)
            ids[sequence] = submission;
    }

    public static GatewaySnapshot Snapshot(JsonElement value, IReadOnlyList<ChatMessage>? paged = null,
        Dictionary<long, string>? submissionIds = null, HashSet<long>? interrupted = null)
    {
        var id = value.Require("session_id");
        var info = value.Get("info");
        var messages = paged ?? value.Items("messages").Where(Visible).Select(Message).ToArray();
        var prompts = value.Items("prompts").Select(item => Prompt(id, item.Require("kind"), item))
            .Concat(value.Items("open_requests").Select(ServerPrompt).OfType<GatewayPrompt>()).ToArray();
        if (prompts.Any(prompt => prompt.SessionId != id))
            throw new InvalidDataException("A gateway prompt belongs to another session.");
        submissionIds ??= [];
        interrupted ??= [];
        if (paged == null)
            foreach (var row in value.Items("messages").Where(Visible)) ReadSubmission(row, submissionIds, interrupted);
        var pending = Pending(value);
        var title = info.String("title");
        if (string.IsNullOrWhiteSpace(title))
        {
            var first = messages.FirstOrDefault(message => message.Role == "user")?.Content;
            title = first is { Length: > 0 } ? first[..Math.Min(first.Length, 90)] : "New chat";
        }
        return new GatewaySnapshot(id, title, info.String("model"), info.String("cwd"), messages, prompts,
            value.Flag("running"), value.Number("revision"), value.Number("execution_generation"),
            value.Number("last_sequence"), value.Require("replay_epoch"), value.Require("subscription_id"), pending, info)
        {
            QueueHeld = value.Flag("queue_held"), SubmissionIds = submissionIds,
            InterruptedSequences = interrupted.ToFrozenSet(),
            TodoState = GatewayTodoState.Parse(value.Get("todo_state"))
        };
    }

    public static GatewayPrompt? ServerPrompt(JsonElement frame)
    {
        var method = frame.String("method");
        var payload = frame.Get("params");
        if (method is not ("approval" or "clarify") || payload.String("session_id") is not { Length: > 0 } sessionId ||
            frame.String("id") is not { Length: > 0 } requestId)
            return null;
        if (method == "clarify" && !payload.Items("questions").Any())
            return null;
        if (method == "approval" && ((payload.String("kind") == "access" && string.IsNullOrWhiteSpace(payload.String("path"))) ||
            (payload.String("kind") == "network" && string.IsNullOrWhiteSpace(payload.String("host")))))
            return null;
        return Prompt(sessionId, method, payload, requestId);
    }

    static GatewayPrompt Prompt(string sessionId, string kind, JsonElement payload, string? requestId = null)
    {
        var questions = payload.Items("questions").ToArray();
        var choices = questions.Length == 1 ? questions[0].Strings("choices") : payload.Strings("choices");
        var text = kind switch
        {
            "clarify" when questions.Length > 0 => string.Join("\n", questions.Select(x => x.String("question"))),
            "clarify" => payload.String("question") ?? "",
            "approval" => string.Join("\n", new[] { "title", "description", "command", "path", "host", "risk", "runs_on",
                    "effect", "file_diff", "edit", "edit_changes", "jobs" }
                .Select(name => payload.Get(name).Text()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct()),
            _ => throw new InvalidDataException("Unrecognized gateway question.")
        };
        return new GatewayPrompt(requestId ?? payload.Require("prompt_id"), sessionId, kind, text, choices,
            requestId is null ? payload.Number("execution_generation") : 0, payload, requestId is not null);
    }

    public static GatewayEvent Event(JsonElement value, bool replayed, string? profileId = null)
    {
        var type = value.Require("type");
        var id = value.String("session_id");
        var payload = type is "btw.complete" or "background.complete" ? default : value.Get("payload");
        var prompt = id is not null && type is "approval.request" or "clarify.request"
            ? Prompt(id, type.Split('.')[0], payload) : null;
        var text = type switch
        {
            "tool.start" => payload.String("name"),
            "tool.complete" => payload.String("summary") ?? payload.String("result_text") ?? payload.Get("result").Text(),
            "message.start" => payload.String("user_text"),
            "error" => payload.String("message") ?? payload.String("error"),
            _ when type.StartsWith("subagent.", StringComparison.Ordinal) => null,
            _ => prompt?.Text ?? payload.String("text") ?? payload.String("content") ?? payload.String("error")
        };
        return new GatewayEvent(type, id, text ?? "", payload, prompt,
            value.String("admission_id") ?? payload.String("admission_id"), value.Long("seq"),
            value.Long("execution_generation") ?? payload.Long("execution_generation"), value.String("replay_epoch"), replayed)
        {
            Pending = type == "session.info" && payload.Get("pending").ValueKind == JsonValueKind.Array ? Pending(payload) : null,
            QueueHeld = payload.Get("queue_held").ValueKind is JsonValueKind.True or JsonValueKind.False ? payload.Flag("queue_held") : null,
            TodoState = type == "todo.updated" && !string.IsNullOrEmpty(id) ? GatewayTodoState.Parse(payload) : null,
            Subagent = type.StartsWith("subagent.", StringComparison.Ordinal) ? SubagentWire.Event(type, value, id, profileId) : null,
            Control = type == "session.control.update" ? GatewayControlWire.Event(value, id, profileId) : null
        };
    }
}
