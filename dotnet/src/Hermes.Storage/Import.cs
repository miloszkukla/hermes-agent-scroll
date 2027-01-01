using System.Globalization;
using System.Text;
using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Storage;

public sealed partial class SessionStore
{
    private const int MaxSessions = 500;
    private const int MaxMessages = 50_000;
    private const int MaxPayload = 64 * 1024 * 1024;

    private readonly record struct ImportMessage(JsonElement Fields, DateTimeOffset? Earliest);
    private sealed record Incoming(JsonElement Session, IEnumerable<ImportMessage> Messages);

    /// <summary>
    /// Accept a Hermes export or a plain array of chat messages. Imported text cannot
    /// assign itself a system role, choose a local directory, or overwrite a chat.
    /// </summary>
    public SessionInfo ImportJson(string json, bool restoreWorkspace = false)
    {
        var sessions = ParseSessions(json);
        if (sessions.Count != 1)
            throw new InvalidDataException("Expected one conversation. Use ImportManyJson for multiple sessions.");
        return Import(sessions, restoreWorkspace)[0];
    }

    /// <summary>Import a JSON array or JSONL session export as one atomic batch.</summary>
    public IReadOnlyList<SessionInfo> ImportManyJson(string json, bool restoreWorkspace = false) =>
        Import(ParseSessions(json), restoreWorkspace);

    private static IReadOnlyList<Incoming> ParseSessions(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxPayload)
            throw new InvalidDataException("This import exceeds 64 MiB. Split it into smaller batches.");
        json = json.TrimStart('\uFEFF');
        JsonElement[] values;
        try
        {
            var root = JsonElement.Parse(json);
            values = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
        }
        catch (JsonException) when (json.Contains('\n'))
        {
            values = json.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonElement.Parse(line)).ToArray();
        }
        if (values.Length == 0)
            throw new InvalidDataException("No conversations to import.");
        if (values.Length > MaxMessages)
            throw new InvalidDataException("Import at most 50,000 messages at once.");
        if (values.All(x => Field(x, "role").ValueKind == JsonValueKind.String))
            return [new Incoming(default, PortableMessages(values))];
        int remaining = MaxMessages;
        return values.Select(item =>
        {
            var messages = Field(item, "messages");
            if (messages.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Each session must contain a messages array.");
            remaining -= messages.GetArrayLength();
            if (remaining < 0)
                throw new InvalidDataException("Import at most 50,000 messages at once.");
            return new Incoming(item, PortableMessages(messages.EnumerateArray()));
        }).ToArray();
    }

    private IReadOnlyList<SessionInfo> Import(IEnumerable<Incoming> sessions, bool restoreWorkspace, bool streamed = false,
        Func<string, string>? redact = null, CancellationToken token = default) => Write(tx =>
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        var imported = new List<string>();
        foreach (var incoming in sessions)
        {
            if (!streamed && imported.Count == MaxSessions)
                throw new InvalidDataException("Import at most 500 sessions at once.");
            var session = incoming.Session;
            var created = Time(session, "started_at") ?? DateTimeOffset.UtcNow;
            var workspace = restoreWorkspace ? String(session, "cwd") : null;
            string? model = String(session, "model");
            if (model != null && redact != null && redact(model) != model)
                model = null;
            var target = InsertSession(tx, "Imported chat", workspace, model, created: created);
            imported.Add(target.Id);
            if (String(session, "id") is { Length: > 0 } source && !ids.TryAdd(source, target.Id))
                throw new InvalidDataException("The import contains duplicate session IDs.");
            if (String(session, "parent_session_id") is { Length: > 0 } parent)
                parents[target.Id] = parent;
            var updated = Time(session, "last_activity_at") ?? created;
            string? title = String(session, "title");
            foreach (var item in incoming.Messages)
            {
                token.ThrowIfCancellationRequested();
                var interrupted = ImportInterruption(item.Fields);
                if (ParseMessage(item, redact) is not { } entry)
                    continue;
                var stored = InsertMessage(tx, target.Id, entry);
                if (interrupted is bool first)
                {
                    using var mark = Command(tx, "INSERT INTO interrupted_messages(message_id,first_row) VALUES($id,$first)",
                        ("id", stored.Sequence), ("first", first));
                    mark.ExecuteNonQuery();
                }
                if (stored.Timestamp > updated)
                    updated = stored.Timestamp.Value;
                if (entry.Visible && stored.Role == "user" && string.IsNullOrWhiteSpace(title))
                    title = stored.Content;
            }

            if (title != null && redact != null)
                title = redact(title);
            string clean = string.IsNullOrWhiteSpace(title) ? "Imported chat" : CleanTitle(string.Concat(title.EnumerateRunes().Take(100)));
            long input = Tokens(session, "input_tokens"), output = Tokens(session, "output_tokens");
            if (!streamed && Field(session, "_hermes_dotnet_usage") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } detail)
                ImportUsage(tx, target.Id, detail, input, output);
            using var finish = Command(tx, """
                UPDATE sessions SET title=$title, updated=$updated, pinned=$pinned, archived=$archived,
                    input_tokens=$input, output_tokens=$output WHERE id=$id
                """, ("title", clean), ("updated", updated.UtcTicks), ("pinned", Flag(session, "pinned")),
                ("archived", Flag(session, "archived")), ("input", input), ("output", output), ("id", target.Id));
            finish.ExecuteNonQuery();
        }

        // Only attach a child to another new chat in this batch. Never follow a
        // source-supplied ID into an existing or different profile's conversation.
        foreach (var (child, externalParent) in parents)
        {
            token.ThrowIfCancellationRequested();
            if (!ids.TryGetValue(externalParent, out var parent))
                continue;
            var visited = new HashSet<string> { child };
            string ancestor = parent;
            while (visited.Add(ancestor))
            {
                if (!parents.TryGetValue(ancestor, out var external) || !ids.TryGetValue(external, out ancestor!))
                {
                    using var link = Command(tx, "UPDATE sessions SET parent=$parent WHERE id=$child",
                        ("parent", parent), ("child", child));
                    link.ExecuteNonQuery();
                    break;
                }
            }
        }
        return imported.Select(id => Require(tx, id)).ToArray();
    });

    private static void ImportUsage(SqliteTransaction tx, string id, JsonElement detail, long input, long output)
    {
        if (detail.ValueKind != JsonValueKind.Array || detail.GetArrayLength() > MaxMessages)
            throw new InvalidDataException("Expected a bounded array of daily token usage.");
        foreach (var item in detail.EnumerateArray())
        {
            long Number(string key)
            {
                var field = Field(item, key);
                if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out long value) || value < 0)
                    throw new InvalidDataException("Invalid usage counter.");
                return value;
            }

            long sent = Number("input_tokens"), received = Number("output_tokens"), requests = Number("requests");
            if (sent > input || received > output || requests == 0 ||
                !DateOnly.TryParseExact(String(item, "day"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day))
                throw new InvalidDataException("Invalid daily usage or inconsistent session totals.");
            string? model = String(item, "model");
            long cached = Number("cached_tokens");
            RecordUsage(tx, id, day, model, sent, received, cached, requests);
            if (Field(item, "codex_unknown_requests").ValueKind != JsonValueKind.Undefined)
            {
                long unknown = Number("codex_unknown_requests");
                CheckUnknownCodex(model, unknown, requests, sent, received, cached);
                RecordUnknownCodex(tx, id, day, model!, unknown);
                requests -= unknown;
            }
            if (Field(item, "service_tiers") is { ValueKind: not JsonValueKind.Undefined } tiers)
                ImportTiers(tx, id, day, model, tiers, sent, received, cached, requests);
            input -= sent;
            output -= received;
        }
    }

    private static StoredMessage? ParseMessage(ImportMessage item, Func<string, string>? redact)
    {
        var row = item.Fields;
        string? role = String(row, "role");
        if (role is "system" or "developer")
            return null;
        if (role is not ("user" or "assistant" or "tool"))
            throw new InvalidDataException("Expected a user, assistant or tool message.");
        bool active = Flag(row, "active", true);
        bool summary = Flag(row, "_compressed_summary");
        if (!active && (!Flag(row, "compacted") || summary))
            return null;
        if (String(row, "display_kind") == "hidden" && !summary)
            return null;

        var files = new List<ChatAttachment>();
        if (redact == null && Field(row, "attachments") is { ValueKind: JsonValueKind.Array } attachments)
        {
            foreach (var file in attachments.EnumerateArray())
            {
                if (String(file, "data_base64") is { } data && String(file, "media_type") is { } mediaType)
                    files.Add(Attachment(String(file, "name") ?? "attachment", mediaType, data));
            }
        }
        string content = Content(Field(row, "content"), redact == null ? files : null, role == "assistant");
        var message = new ChatMessage(role, content, Calls(Field(row, "tool_calls")),
            String(row, "tool_call_id"), String(row, "tool_name") ?? String(row, "name"),
            Flag(row, "is_error") || role == "assistant" && String(row, "display_kind") == "failed_turn",
            Timestamp: item.Earliest ?? Time(row, "timestamp"),
            Attachments: files.Count > 0 ? files.ToArray() : null,
            Reasoning: String(row, "reasoning") ?? String(row, "reasoning_content"));
        if (redact != null)
        {
            message = message with
            {
                Content = redact(message.Content),
                ToolCallId = message.ToolCallId == null ? null : redact(message.ToolCallId),
                ToolName = message.ToolName == null ? null : redact(message.ToolName),
                ToolCalls = message.ToolCalls?.Select(call => new ToolCall(
                    redact(call.Id), redact(call.Name), SafeArguments(redact(call.Arguments)))).ToArray(),
                Reasoning = null
            };
        }
        return new StoredMessage(message, active, !summary);
    }

    private static string SafeArguments(string arguments)
    {
        try { return JsonElement.Parse(arguments).ValueKind == JsonValueKind.Object ? arguments : "{}"; }
        catch (JsonException) { return "{}"; }
    }

    private static IReadOnlyList<ToolCall>? Calls(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } raw)
            value = JsonElement.Parse(raw);
        if (value.ValueKind != JsonValueKind.Array)
            return null;
        var calls = new List<ToolCall>();
        foreach (var call in value.EnumerateArray())
        {
            var function = Field(call, "function");
            if (function.ValueKind != JsonValueKind.Object)
                function = call;
            var args = Field(function, "arguments");
            string arguments = args.ValueKind switch
            {
                JsonValueKind.String => args.GetString()!,
                JsonValueKind.Undefined or JsonValueKind.Null => "{}",
                _ => args.GetRawText()
            };
            calls.Add(new ToolCall(String(call, "id") ?? String(call, "call_id") ?? "",
                String(function, "name") ?? throw new InvalidDataException("A tool call has no name."), arguments));
        }
        return calls.Count > 0 ? calls.ToArray() : null;
    }

    private static string Content(JsonElement content, List<ChatAttachment>? files, bool assistant)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return "";
            case JsonValueKind.String:
                return content.GetString()!;
            case JsonValueKind.Array:
                return string.Join("\n", content.EnumerateArray().Select(part => Content(part, files, assistant)).Where(s => s.Length > 0));
            case JsonValueKind.Object:
                // Reasoning and tool-use parts can also have text/content fields.
                // Never flatten those fields into an assistant's visible answer.
                if (assistant)
                {
                    var type = Field(content, "type");
                    if (type.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                    {
                        if (content.EnumerateObject().All(p => p.Name is "type" or "text" or "content"))
                            return String(content, "text") ?? String(content, "content") ?? "";
                        if (Field(content, "image_url").ValueKind == JsonValueKind.Undefined) return "";
                    }
                    else if (type.ValueKind != JsonValueKind.String) return "";
                    else if (type.GetString() is "text" or "input_text" or "output_text")
                        return String(content, "text") ?? String(content, "content") ?? "";
                    else if (type.GetString() is not ("image" or "image_url" or "input_image" or "output_image")) return "";
                }
                else if ((String(content, "text") ?? String(content, "content")) is { } text)
                    return text;
                var url = String(content, "image_url") ?? String(Field(content, "image_url"), "url");
                if (url != null)
                {
                    int split = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                    if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && split > 11)
                    {
                        if (files == null)
                            return assistant ? "" : "[Image omitted during migration]";
                        files.Add(Attachment($"image-{files.Count + 1}", url[5..split], url[(split + 8)..]));
                        return "";
                    }
                    return assistant ? "" : "[External image omitted]";
                }
                return assistant ? "" : "[Non-text content omitted]";
            default:
                return assistant ? "" : content.GetRawText();
        }
    }

    private static ChatAttachment Attachment(string name, string mediaType, string data)
    {
        if (!System.Buffers.Text.Base64.IsValid(data, out int bytes) || bytes > 5 * 1024 * 1024)
            throw new InvalidDataException("Expected a Base64 attachment of at most 5 MiB.");
        return new ChatAttachment(Path.GetFileName(name.Replace('\\', '/')), mediaType, data);
    }

    private static JsonElement Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement row, string name) =>
        Field(row, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long Tokens(JsonElement row, string name) =>
        Field(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out long count) ? Math.Max(0, count) : 0;

    private static bool Flag(JsonElement row, string name, bool fallback = false) =>
        Field(row, name).ToString() switch
        {
            "true" or "True" or "1" => true,
            "false" or "False" or "0" => false,
            _ => fallback
        };

    private static DateTimeOffset? Time(JsonElement row, string name)
    {
        var value = Field(row, name);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (decimal.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds is >= -62135596800m and < 253402300800m)
            return DateTimeOffset.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond));
        if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var timestamp))
            return timestamp;
        throw new InvalidDataException($"Invalid timestamp in {name}.");
    }
}
