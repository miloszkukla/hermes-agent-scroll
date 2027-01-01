using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>A text turn selected from one mounted owner. Only this instance can confirm or retry the cut.</summary>
public sealed class GatewayRewind
{
    internal GatewayRewind(GatewayRewindOwner owner, object mount, long revision, long generation,
        long row, string text, int turns, int total, int? requestedTurns)
    {
        Owner = owner;
        Mount = mount;
        Revision = revision;
        ExecutionGeneration = generation;
        TargetMessageId = row;
        Text = text;
        TurnsBack = turns;
        Total = total;
        RequestedTurns = requestedTurns;
    }

    public string SessionId => Owner.SessionId;
    public long TargetMessageId { get; }
    public string Text { get; }
    public int TurnsBack { get; }
    public int Number => Total - TurnsBack + 1;
    public int Total { get; }
    public long Revision { get; }
    public long ExecutionGeneration { get; }
    public string RequestId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>A mutation was sent and still needs its receipt or a verified refresh.</summary>
    public bool Pending => Volatile.Read(ref Outstanding);
    public bool Committed => Volatile.Read(ref Count) > 0;
    internal GatewayRewindOwner Owner { get; }
    internal object Mount { get; }
    internal int? RequestedTurns { get; }
    internal bool Outstanding;
    internal int Count;
    internal int InFlight;
}

public sealed record GatewayRewindResult(GatewaySnapshot Snapshot, string Text, int RewoundCount, long TargetMessageId);

internal sealed record GatewayRewindOwner(string SessionId, string StoredId, string ProfileId, string? ProfileName,
    string InstanceId, string Scope, long? AuthorityEpoch);

internal static class GatewayRewindWire
{
    static InvalidDataException BadReceipt() =>
        new("The gateway rewind receipt did not match the selected turn. Check the conversation before retrying.");

    static InvalidOperationException Unsupported() =>
        new("Only complete, saved text prompts without attachments can be rewound.");

    internal static void Unique(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid gateway rewind data.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in value.EnumerateObject())
            if (!keys.Add(member.Name)) throw new InvalidDataException("Duplicate gateway rewind field.");
    }

    static bool Present(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Number => !value.TryGetInt64(out long n) || n != 0,
        _ => true
    };

    static bool HasMedia(JsonElement source)
    {
        if (source.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return false;
        Unique(source);
        foreach (var member in source.EnumerateObject())
        {
            if (member.Name == "attachment_count")
            {
                if (source.Long("attachment_count") != 0) return true;
                continue;
            }
            if ((member.Name.Contains("attach", StringComparison.OrdinalIgnoreCase) ||
                member.Name is "images" or "image" or "image_url" or "image_paths" or "files" or "file" or
                    "media" or "media_urls" or "audio" or "video" or "tool_calls" or "api_content") && Present(member.Value))
                return true;
        }
        return false;
    }

    // Follow main's retryable_user_text. Never round-trip the lossy display projection,
    // a local path, an image placeholder or an annotated text part as the next user prompt.
    static string Text(JsonElement row)
    {
        var meta = row.Get("display_metadata");
        if (HasMedia(row) || HasMedia(meta) || Present(row.Get("truncated")) || Present(row.Get("streaming")) ||
            Present(meta.Get("withheld_prompt")) || Present(row.Get("is_error")) ||
            Present(row.Get("_merged_turn_spans")) || Present(row.Get("_merged_turn_prefix")) ||
            row.Get("display_kind").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
            throw Unsupported();
        var content = row.Get("content");
        if (content.ValueKind == JsonValueKind.Undefined) content = row.Get("text");
        string text;
        if (content.ValueKind == JsonValueKind.String)
            text = content.GetString()!;
        else if (content.ValueKind == JsonValueKind.Array && content.GetArrayLength() <= 4096)
        {
            var builder = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String) builder.Append(part.GetString());
                else
                {
                    Unique(part);
                    if (part.String("type") is not ("text" or "input_text" or "output_text") ||
                        part.String("text") is not { } chunk || part.EnumerateObject().Any(x => x.Name is not ("type" or "text")))
                        throw Unsupported();
                    builder.Append(chunk);
                }
            }
            text = builder.ToString();
        }
        else throw Unsupported();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 * 1024 || text.Contains('\0') ||
            text.Contains("@file:", StringComparison.OrdinalIgnoreCase) || text.Contains("@image:", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("data:image/", StringComparison.OrdinalIgnoreCase) || text.Trim() is "[image]" or "[attachment]" ||
            row.String("display_content") is { } display && display != text || row.String("text") is { } shown && shown != text ||
            meta.String("typed_ask") is { } typed && typed != text)
            throw Unsupported();
        return text;
    }

    static bool Candidate(JsonElement row)
    {
        if (row.String("role") != "user" || !GatewayJson.Visible(row) ||
            row.Get("display_metadata").String("presentation") == "notice" ||
            row.String("display_kind") is not (null or "" or "steer") || Present(row.Get("archived")) ||
            Present(row.Get("compacted")) || row.Get("active").ValueKind == JsonValueKind.False || row.Long("active") == 0 ||
            row.String("row_kind") == "compaction" || Present(row.Get("_compressed_summary")) ||
            Present(row.Get("display_metadata").Get("compaction_inflight_task_restatement")))
            return false;
        if (row.Get("display_metadata").String("presentation") == "user") return true;
        var text = (row.String("content") ?? row.String("text"))?.TrimStart();
        return text == null || !(text.StartsWith("[CONTEXT COMPACTION", StringComparison.Ordinal) ||
            text.StartsWith("[CONTEXT SUMMARY]", StringComparison.Ordinal) ||
            text.StartsWith("Cronjob Response: ", StringComparison.Ordinal) ||
            text.StartsWith("[System: The active model for this chat has changed to ", StringComparison.Ordinal) ||
            text.StartsWith("[System note: the language server reported problems", StringComparison.Ordinal) ||
            text.StartsWith("Continue from the compressed conversation context above.", StringComparison.Ordinal) ||
            text.StartsWith("[IMPORTANT: Background process ", StringComparison.Ordinal) ||
            text.StartsWith("[IMPORTANT: Shell hook wake.", StringComparison.Ordinal));
    }

    internal static IReadOnlyList<GatewayRewind> Select(JsonElement data, GatewayRewindOwner owner, object mount,
        int? turnsBack, long? targetId)
    {
        if (data.Get("info").Flag("archived")) throw new InvalidOperationException("Unarchive this conversation before rewinding.");
        if (data.Get("running").ValueKind != JsonValueKind.False || Present(data.Get("pending")) ||
            Present(data.Get("prompts")) || Present(data.Get("open_requests")) || Present(data.Get("queue_held")))
            throw new InvalidOperationException("Finish or cancel the current turn and queued prompts before rewinding.");
        var messages = data.Get("messages");
        if (messages.ValueKind != JsonValueKind.Array || Present(data.Get("messages_omitted")))
            throw new InvalidOperationException("This chat cannot supply a complete transcript for rewind.");
        var seen = new HashSet<long>();
        var prompts = new List<JsonElement>();
        foreach (var row in messages.EnumerateArray())
        {
            Unique(row);
            if (row.Long("row_id") is > 0 and { } id && !seen.Add(id))
                throw new InvalidDataException("The gateway returned duplicate message IDs.");
            if (Candidate(row)) prompts.Add(row);
        }
        bool picker = targetId == null && turnsBack == null;
        var options = new List<GatewayRewind>();
        for (int i = prompts.Count - 1; i >= 0 && options.Count < 200; i--)
        {
            var row = prompts[i];
            var id = row.Long("row_id");
            int turns = prompts.Count - i;
            if (targetId.HasValue && id != targetId ||
                turnsBack.HasValue && turnsBack != (turnsBack < 0 ? -(i + 1) : turns)) continue;
            try
            {
                if (id is not > 0 || row.String("session_id") is { } source && source != owner.StoredId)
                    throw Unsupported();
                options.Add(new GatewayRewind(owner, mount, data.Number("revision"), data.Number("execution_generation"),
                    id.Value, Text(row), turns, prompts.Count, turnsBack));
            }
            catch (InvalidOperationException) when (picker) { }
        }
        return options.AsReadOnly();
    }

    internal static int Receipt(JsonElement data, GatewayRewind selection)
    {
        Unique(data);
        var target = data.Get("target_message");
        Unique(target);
        if (data.String("session_id") != selection.SessionId || data.String("operation") != "rewind" ||
            data.Get("status").ValueKind != JsonValueKind.Undefined ||
            data.Get("request_id").ValueKind != JsonValueKind.Undefined && data.String("request_id") != selection.RequestId ||
            data.Get("profile_id").ValueKind != JsonValueKind.Undefined && data.String("profile_id") != selection.Owner.ProfileId ||
            data.Get("profile").ValueKind != JsonValueKind.Undefined && data.String("profile") != selection.Owner.ProfileName ||
            data.Get("instance_id").ValueKind != JsonValueKind.Undefined && data.String("instance_id") != selection.Owner.InstanceId ||
            data.Long("revision") != selection.Revision + 1 || data.Long("execution_generation") != selection.ExecutionGeneration + 1 ||
            data.Long("rewound_count") is not (>= 1 and <= int.MaxValue and { } count) || count < selection.TurnsBack ||
            target.Long("id") != selection.TargetMessageId || !Candidate(target) ||
            target.Get("content").ValueKind is not (JsonValueKind.Array or JsonValueKind.String) ||
            target.Get("session_id").ValueKind != JsonValueKind.Undefined && target.String("session_id") != selection.Owner.StoredId ||
            target.Get("row_id").ValueKind != JsonValueKind.Undefined && target.Long("row_id") != selection.TargetMessageId)
            throw BadReceipt();
        try
        {
            if (Text(target) != selection.Text) throw BadReceipt();
        }
        catch (InvalidOperationException) { throw BadReceipt(); }
        return (int)count;
    }
}
