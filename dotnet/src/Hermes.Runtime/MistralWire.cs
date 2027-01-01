using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Runtime;

internal static class MistralWire
{
    internal static bool Matches(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.IdnHost.TrimEnd('.') is "api.mistral.ai" or "codestral.mistral.ai";

    internal static Func<string, string> ToolIds(ProviderOptions options, IReadOnlyList<ChatMessage> rows)
    {
        if (!Matches(new Uri(options.BaseUrl))) return static id => id;

        // Reserve every valid original first. A generated ID must never displace an authentic
        // Mistral ID, even when the authentic call occurs later in the conversation.
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (row.ToolCalls != null)
                foreach (var call in row.ToolCalls)
                    if (Valid(call.Id))
                        reserved.Add(call.Id);

        var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
        return id =>
        {
            if (Valid(id)) return id;
            if (mapped.TryGetValue(id, out var value)) return value;
            value = Allocate(id, reserved);
            mapped.Add(id, value);
            return value;
        };
    }

    private static bool Valid(string id) => id.Length == 9 && id.All(char.IsAsciiLetterOrDigit);

    private static string Allocate(string id, HashSet<string> reserved)
    {
        // Match main's least-significant-first base62 rendering of the first eight digest bytes.
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        ulong start = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        Span<char> chars = stackalloc char[9];
        while (true)
        {
            ulong number = start;
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = alphabet[(int)(number % 62)];
                number /= 62;
            }
            string candidate = new(chars);
            if (reserved.Add(candidate)) return candidate;
            start = unchecked(start + 1);
        }
    }

    // Mistral can deliver typed thinking beside visible text. Do not flatten signed or
    // malformed structures into an unsigned replay field, even when an earlier fragment was valid.
    internal static bool ReadThinking(JsonElement delta, string? reasoning, Func<int, bool> reserve, StringBuilder buffer)
    {
        bool direct = !string.IsNullOrEmpty(reasoning);
        if (direct && reserve(reasoning!.Length)) buffer.Append(reasoning);
        foreach (var block in delta.Items("content"))
        {
            if (block.Text("type") == "redacted_thinking") return false;
            if (block.Text("type") is not ("thinking" or "reasoning")) continue;
            if (Signed(block)) return false;
            var body = block.Field("thinking");
            if (body.ValueKind == JsonValueKind.Undefined) body = block.Field("text");
            if (body.ValueKind == JsonValueKind.String)
            {
                if (!direct) Append(body.GetString()!);
            }
            else if (body.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in body.EnumerateArray())
                {
                    if (part.Text("type") != "text" || part.Text("text") is not { } text || Signed(part))
                        return false;
                    if (!direct) Append(text);
                }
            }
            else return false;
        }
        return true;

        void Append(string text)
        {
            if (reserve(text.Length)) buffer.Append(text);
        }
    }

    private static bool Signed(JsonElement block) =>
        block.Field("signature").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
        block.Field("data").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
        block.Field("encrypted_content").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    internal static object WithThinking(object content, string reasoning)
    {
        var parts = new List<object> { new { type = "thinking", thinking = new[] { new { type = "text", text = reasoning } } } };
        if (content is string { Length: > 0 } text)
            parts.Add(new { type = "text", text });
        else if (content is IEnumerable<object> blocks)
            parts.AddRange(blocks);
        return parts;
    }
}
