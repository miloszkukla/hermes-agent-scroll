using System.Text;
using System.Text.Json;

namespace Hermes.Speech;

internal static class TranscriptReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static SpeechTranscript Parse(byte[] bytes, bool allowPlainText)
    {
        string body;
        try { body = StrictUtf8.GetString(bytes).TrimStart('\uFEFF').Trim(); }
        catch (DecoderFallbackException) { throw Invalid(); }
        if (body.Length == 0) throw Invalid();
        if (body.StartsWith('<') || body.Contains('\0')) throw Invalid();
        if (allowPlainText && body[0] is not ('{' or '[' or '"')) return new(body);

        JsonElement root;
        try
        {
            root = JsonElement.Parse(body, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            if (allowPlainText && body[0] == '{') return new(body);
            throw Invalid();
        }
        if (root.ValueKind == JsonValueKind.String) return new(root.GetString()!.Trim());
        if (root.ValueKind != JsonValueKind.Object || Error(root) || Text(root, "text") is not { } text)
            throw Invalid();
        string? language = Text(root, "language") ?? Text(root, "language_code");
        if (language?.Length > 64 || language?.Any(char.IsControl) == true) language = null;
        double? confidence = root.TryGetProperty("language_probability", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double probability) &&
            probability is >= 0 and <= 1 ? probability : null;

        // Some compatible gateways serialize the entire transcript envelope into "text".
        // Stop at literal dictation, including a JSON object with no transcript field.
        text = text.Trim();
        for (int layer = 0; layer < 8 && text.StartsWith('{'); layer++)
        {
            JsonElement inner;
            try { inner = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false }); }
            catch (JsonException) { break; }
            if (inner.ValueKind != JsonValueKind.Object) break;
            if (Error(inner)) throw Invalid();
            if (Text(inner, "text") is not { } nested) break;
            text = nested.Trim();
        }
        if (text.Contains('\0')) throw Invalid();
        return new(text, language, confidence);
    }

    private static bool Error(JsonElement value) =>
        value.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
        value.TryGetProperty("detail", out var detail) && detail.ValueKind != JsonValueKind.Null;

    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static InvalidDataException Invalid() =>
        new("The transcription service did not return a valid transcript.");
}
