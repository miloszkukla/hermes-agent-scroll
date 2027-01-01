using System.Text;
using System.Text.Json.Serialization;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Server;

internal enum TurnKind { Chat, Session, Response, Run }

internal sealed record TurnInput(
    TurnKind Kind,
    string? Session,
    string? Conversation,
    string? PreviousResponse,
    string? Instructions,
    IReadOnlyList<ChatMessage> History,
    ChatMessage Prompt,
    bool Stream,
    bool Store,
    string? RetryKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? IfBusy = null)
{
    internal string Fingerprint() => ApiInput.Hash(JsonSerializer.Serialize(this with { Stream = false }));

    internal static async Task<TurnInput> ReadAsync(HttpContext context, TurnKind kind, bool forceStream = false)
    {
        const int maxText = 1_000_000;
        var body = await context.BodyAsync();
        if (body.Integer("n") is not (null or 1))
            throw new ApiError("Only one completion is supported.");
        foreach (var key in new[] { "tools", "functions", "tool_choice", "provider", "base_url", "api_key",
                                     "workspace", "toolsets", "enabled_toolsets", "model_override", "runtime" })
            if (!body.Field(key).Empty())
                throw new ApiError("The server controls model routing and tools.");
        _ = body.String("model"); // Accepted as a client alias. Never use as a provider or endpoint selector.
        bool stream = body.Boolean("stream") ?? false;
        bool store = body.Boolean("store") ?? true;
        if (kind == TurnKind.Run && stream)
            throw new ApiError("Subscribe to the run events endpoint for streaming.");
        string? ifBusy = null;
        if (!body.Field("if_busy").Empty())
        {
            var policy = body.Field("if_busy");
            if (kind != TurnKind.Run || policy.ValueKind != JsonValueKind.String ||
                policy.GetString() is not ("queue" or "steer" or "interrupt"))
                throw new ApiError("Use queue, steer or interrupt on POST /v1/runs.", 400, "invalid_if_busy");
            ifBusy = policy.GetString();
        }

        string? explicitId = kind == TurnKind.Session ? context.Route() : body.String("session_id");
        string? headerId = context.Header("X-Hermes-Session-Id");
        if (headerId != null && explicitId != null && headerId != explicitId)
            throw new ApiError("Conflicting session identifiers.");
        string? session = explicitId ?? headerId;
        string? conversation = context.Header("X-Hermes-Session-Key");
        string? previous = null;
        if (kind is TurnKind.Response or TurnKind.Run)
        {
            previous = body.String("previous_response_id");
            var value = body.Field("conversation");
            if (!value.Empty())
            {
                if (conversation != null) throw new ApiError("Supply only one conversation key.");
                conversation = value.ValueKind == JsonValueKind.Object
                    ? value.String("id") ?? throw new ApiError("Missing conversation ID.")
                    : body.String("conversation");
            }
        }
        if (new[] { session, conversation, previous }.Count(x => x is not null) > 1)
            throw new ApiError("Choose one session, conversation key or previous response.");
        if (new[] { session, conversation, previous }.Any(x => x != null && (string.IsNullOrWhiteSpace(x) || x.Any(char.IsControl))))
            throw new ApiError("Invalid conversation identifier.");

        string? retry = context.Header("Idempotency-Key", 255);
        if (retry != null)
        {
            if (retry.Contains(' ')) throw new ApiError("Invalid Idempotency-Key header.");
            if (!store && kind == TurnKind.Response)
                throw new ApiError("Idempotent Responses requests require storage.");
            retry = ApiInput.Hash($"{kind}\n{session}\n{retry}");
        }

        var instructions = new List<string>();
        var turns = new List<ChatMessage>();
        int images = 0;
        int remaining = maxText;
        if (body.String("instructions", maxText) is { Length: > 0 } system)
        {
            instructions.Add(system);
            remaining -= system.Length;
        }

        async Task ReadMessageAsync(JsonElement item)
        {
            if (turns.Count >= 1000) throw new ApiError("Too many messages.");
            string role = item.String("role") ?? throw new ApiError("Missing message role.");
            if (role is not ("user" or "assistant" or "system" or "developer") || !item.Field("tool_calls").Empty())
                throw new ApiError("Unsupported message role or tool history.");
            var content = item.Field("content");
            var text = new StringBuilder();
            List<ChatAttachment>? attachments = null;
            if (content.ValueKind == JsonValueKind.String)
                text.Append(item.String("content", remaining));
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (part.String("type") is "text" or "input_text" or "output_text")
                    {
                        text.Append(part.String("text", remaining - text.Length) ?? throw new ApiError("Missing text."));
                        continue;
                    }
                    if (part.String("type") is not ("image_url" or "input_image") || role != "user")
                        throw new ApiError("Unsupported content part.");
                    if (++images > Attachments.Limit) throw new ApiError("Too many images.");
                    var image = part.Field("image_url");
                    const int maxEncoded = 7_000_000;
                    var url = image.ValueKind == JsonValueKind.Object
                        ? image.String("url", maxEncoded) : part.String("image_url", maxEncoded);
                    (attachments ??= []).Add(await ReadImageAsync(url, images, context.RequestAborted));
                }
            }
            else throw new ApiError("Expected text or a content array.");
            remaining -= text.Length;
            string message = text.ToString();
            if (string.IsNullOrWhiteSpace(message) && attachments is null)
                throw new ApiError("Message is empty.");
            if (role is "system" or "developer")
            {
                if (turns.Count > 0) throw new ApiError("Instructions must precede the conversation.");
                instructions.Add(message);
            }
            else turns.Add(new(role, message, Attachments: attachments));
        }

        if (kind == TurnKind.Run && !body.Field("conversation_history").Empty())
        {
            var history = body.Field("conversation_history");
            if (history.ValueKind != JsonValueKind.Array) throw new ApiError("Invalid conversation history.");
            foreach (var entry in history.EnumerateArray()) await ReadMessageAsync(entry);
        }
        string inputKey = kind == TurnKind.Chat ? "messages" : "input";
        if (kind == TurnKind.Session && body.Field(inputKey).Empty()) inputKey = "message";
        var input = body.Field(inputKey);
        if (input.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in input.EnumerateArray()) await ReadMessageAsync(entry);
        }
        else if (input.ValueKind == JsonValueKind.String && kind != TurnKind.Chat)
            turns.Add(new("user", body.String(inputKey, remaining)!));
        else if (input.ValueKind == JsonValueKind.Object && kind == TurnKind.Session)
            await ReadMessageAsync(input);
        else throw new ApiError($"Invalid or missing {inputKey}.");

        if (turns.Count == 0 || turns[^1].Role != "user" ||
            (string.IsNullOrWhiteSpace(turns[^1].Content) && turns[^1].Attachments is null))
            throw new ApiError("The last message must be a non-empty user message.");

        var prompt = turns[^1];
        turns.RemoveAt(turns.Count - 1);
        return new(kind, session, conversation, previous,
            instructions.Count == 0 ? null : string.Join("\n\n", instructions),
            turns, prompt, forceStream || stream, store, retry, ifBusy);
    }

    private static async Task<ChatAttachment> ReadImageAsync(string? url, int number, CancellationToken token)
    {
        int comma = url?.IndexOf(',') ?? -1;
        if (url is null || comma < 0 || !url.StartsWith("data:image/", StringComparison.Ordinal) ||
            !url[..comma].EndsWith(";base64", StringComparison.Ordinal))
            throw new ApiError("Provide inline base64 image data. Remote URLs are disabled.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(url[(comma + 1)..]); }
        catch (FormatException) { throw new ApiError("Invalid image data."); }
        using var stream = new MemoryStream(bytes, writable: false);
        var image = await Attachments.ReadAsync($"image-{number}", stream, token);
        if (!image.MediaType.StartsWith("image/", StringComparison.Ordinal) ||
            !url.StartsWith($"data:{image.MediaType};base64,", StringComparison.Ordinal))
            throw new ApiError("Unsupported or mismatched image format.");
        return image;
    }
}
