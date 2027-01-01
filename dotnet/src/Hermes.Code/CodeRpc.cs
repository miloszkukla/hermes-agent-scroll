using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Code;

internal sealed class CodeRpc(
    string[] enabled, int maximum, Func<ToolCall, CancellationToken, Task<ToolResult>> dispatch, IReadOnlyList<string> secrets)
{
    internal const int MaxRequestBytes = 64 * 1024;
    internal const int MaxReplyBytes = 512 * 1024;
    private const int MaxTotalReplyBytes = 4 * 1024 * 1024;
    private static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    // This is the entire upstream callback allowlist. It is checked again for each child request.
    internal static readonly IReadOnlyDictionary<string, string> Signatures = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["web_search"] = "query, limit=5",
        ["web_extract"] = "urls, char_limit=None",
        ["read_file"] = "path, offset=1, limit=2000",
        ["write_file"] = "path, content, cross_profile=False",
        ["search_files"] = "pattern, target='content', path='.', file_glob=None, limit=50, offset=0, output_mode='content', context=0, order='discovery'",
        ["patch"] = "path=None, old_string=None, new_string=None, replace_all=False, mode=None, patch=None, cross_profile=False",
        ["terminal"] = "command, timeout=None, workdir=None"
    };

    internal static string[] Allowed(CodeOptions options, IEnumerable<ToolDefinition> tools) =>
        options.MaxToolCalls == 0 ? [] : Signatures.Keys.Intersect(tools.Select(tool => tool.Name), StringComparer.Ordinal).ToArray();

    internal string[] Enabled { get; } = enabled;
    internal List<string> Calls { get; } = [];
    internal List<object> Errors { get; } = [];
    private int _requests;
    private int _replyBytes;
    private readonly string[] _masks = secrets.Where(s => !string.IsNullOrEmpty(s))
        .SelectMany(s => new[] { s, JsonSerializer.Serialize(s)[1..^1] }).Distinct(StringComparer.Ordinal).ToArray();

    internal string Clean(string text) => SecretRedactor.Redact(Terminal.CleanOutput(text), _masks);

    internal async Task<byte[]> HandleAsync(ReadOnlyMemory<byte> frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (frame.Length > MaxRequestBytes || ++_requests > maximum + 8)
            throw new CodeFailure("Python exceeded the callback request budget.");
        string name;
        string arguments;
        try
        {
            using var request = JsonDocument.Parse(frame, Json);
            var body = request.RootElement;
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => p.Name is not ("tool" or "args")) ||
                !body.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String ||
                !body.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object)
                return Refuse("Invalid callback request.");
            name = tool.GetString()!;
            if (!Signatures.TryGetValue(name, out var signature) || !Enabled.Contains(name, StringComparer.Ordinal))
                return Refuse("That tool is not available in this Python run.");
            if (Calls.Count >= maximum)
                return Refuse("Tool call limit reached.", name);
            if (_replyBytes >= MaxTotalReplyBytes)
                return Refuse("The callback output budget has been exhausted.", name);

            // Validate independently of the generated helpers. In particular, terminal is foreground only.
            var fields = signature.Split(", ").Select(value => value.Split('=')[0]).ToHashSet(StringComparer.Ordinal);
            var values = new Dictionary<string, JsonElement>();
            foreach (var property in args.EnumerateObject())
            {
                if (!fields.Contains(property.Name))
                    return Refuse("Unsupported callback parameter.", name);
                if (property.Name == "cross_profile")
                {
                    if (property.Value.ValueKind != JsonValueKind.False)
                        return Refuse("Cross-profile operations are unavailable.", name);
                    continue;
                }
                if (property.Name == "mode")
                    return Refuse("Use exact text replacement or supply the complete patch.", name);
                values[property.Name] = property.Value;
            }
            arguments = JsonSerializer.Serialize(values);
            if (Encoding.UTF8.GetByteCount(arguments) > MaxRequestBytes)
                return Refuse("Reduce the size of the callback arguments.", name);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Refuse("Invalid callback request.");
        }

        Calls.Add(name);
        ToolResult result;
        try
        {
            var call = new ToolCall("code_" + Guid.NewGuid().ToString("N"), name, arguments);
            result = await dispatch(call, token).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Refuse("The requested tool failed. Check its effects before retrying.", name);
        }

        if (result.Attachments is { Count: > 0 } || result.Content.Length > MaxReplyBytes)
            return Refuse("The tool ran but its result is too large or contains an attachment. Do not repeat changes.", name);
        var text = result.Content;
        if (_masks.Length != 0 && text.Contains('\\'))
        {
            // Normalize equivalent JSON escape sequences before matching serialized secret values.
            try
            {
                using var raw = JsonDocument.Parse(text, Json);
                text = JsonSerializer.Serialize(raw.RootElement);
            }
            catch (JsonException) { }
        }
        text = Clean(text);
        byte[] response;
        try
        {
            using var parsed = JsonDocument.Parse(text, Json);
            response = parsed.RootElement.ValueKind == JsonValueKind.Object
                ? JsonSerializer.SerializeToUtf8Bytes(parsed.RootElement) : Wrap(text, result.IsError);
        }
        catch (JsonException)
        {
            response = Wrap(text, result.IsError);
        }
        if (response.Length > MaxTotalReplyBytes - _replyBytes) _replyBytes = MaxTotalReplyBytes;
        if (response.Length > MaxReplyBytes || _replyBytes >= MaxTotalReplyBytes)
            return Refuse("The tool ran but its result exceeds the output budget. Do not repeat changes.", name);
        _replyBytes += response.Length;
        if (result.IsError) Errors.Add(new { tool = name, error = "Tool returned an error." });
        return response;
    }

    private byte[] Refuse(string message, string? name = null)
    {
        Errors.Add(new { tool = name, error = message });
        return Wrap(message, true);
    }

    private static byte[] Wrap(string text, bool error) =>
        error ? JsonSerializer.SerializeToUtf8Bytes(new { error = text }) : JsonSerializer.SerializeToUtf8Bytes(new { output = text });
}
