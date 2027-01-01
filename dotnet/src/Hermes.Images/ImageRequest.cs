using System.Net.Http.Headers;
using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Images;

internal sealed class ImageRequestException(string message) : Exception(message);

internal sealed record ImageRequest(string Prompt, string Aspect, string Size)
{
    internal static ImageRequest Parse(ToolCall call)
    {
        if (call.Name != "image_generate" || string.IsNullOrWhiteSpace(call.Arguments) || call.Arguments.Length > 200_000)
            throw new ImageRequestException("Supply an image prompt and optional aspect_ratio.");
        using var args = JsonDocument.Parse(call.Arguments,
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
        var root = args.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => p.Name is not ("prompt" or "aspect_ratio")) ||
            !root.TryGetProperty("prompt", out var value) || value.ValueKind != JsonValueKind.String)
            throw new ImageRequestException("Supply a text prompt and optional aspect_ratio. Editing and image URLs are unsupported.");
        var prompt = value.GetString()!;
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32_000 ||
            prompt.Any(c => c is '\u200B' or '\u200E' or '\u200F' or '\uFEFF' ||
                FileAccessPolicy.UnsafeControl(c) && c is not ('\n' or '\r' or '\t')) ||
            prompt.Replace("\r\n", "").Contains('\r'))
            throw new ImageRequestException("Supply up to 32,000 characters of visible prompt text.");

        var aspect = "landscape";
        if (root.TryGetProperty("aspect_ratio", out var ratio))
            aspect = ratio.ValueKind == JsonValueKind.String ? ratio.GetString()!.Trim().ToLowerInvariant() : "";
        var size = aspect switch
        {
            "landscape" => "1536x1024",
            "portrait" => "1024x1536",
            "square" => "1024x1024",
            _ => throw new ImageRequestException("Choose landscape, portrait or square.")
        };
        return new ImageRequest(prompt, aspect, size);
    }

    internal ApprovalRequest Approval(ImageOptions options) => new("image_generate", "Generate one image",
        "This sends the prompt below to the image provider and may incur charges.\n\n" +
        $"Endpoint\n{options.Endpoint.AbsoluteUri}\n\nModel\n{options.Model}\n\n" +
        $"Credential\n{(string.IsNullOrEmpty(options.KeyVariable) ? "None" : "Environment variable " + options.KeyVariable)}\n\n" +
        $"Output\n{Aspect}, {Size}, quality {options.Quality ?? "provider default"}\n\n" +
        $"Time limit\n{options.TimeoutSeconds} seconds\n\nSave in this profile\n{ImageCache.Folder}/\n\nPrompt\n{Prompt}");

    internal HttpRequestMessage CreateMessage(ImageOptions options, string? key)
    {
        var fields = new Dictionary<string, object>
        {
            ["model"] = options.Model, ["prompt"] = Prompt, ["size"] = Size, ["n"] = 1
        };
        if (options.Quality != null) fields["quality"] = options.Quality;
        if (options.RequestBase64) fields["response_format"] = "b64_json";

        var message = new HttpRequestMessage(HttpMethod.Post, options.Endpoint);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (key != null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        message.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(fields));
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return message;
    }
}
