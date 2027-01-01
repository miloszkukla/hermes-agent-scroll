using System.Text;
using System.Text.Json;
using Hermes.Core;
using SkiaSharp;

namespace Hermes.Tools;

internal static class WorkspaceImage
{
    private const int MaxInput = 5 * 1024 * 1024;
    private const int MaxDimension = 2048;

    public static ToolResult Load(FileAccessPolicy scope, JsonElement args, CancellationToken token)
    {
        var path = scope.Resolve(args.Require("image_url"));
        var question = args.Require("question");
        var data = scope.ReadBytes(path, MaxInput);
        using var input = new MemoryStream(data);
        using var codec = SKCodec.Create(input) ?? throw new InvalidDataException("This file is not a supported image.");
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp))
            throw new InvalidDataException("Choose a PNG, JPEG, GIF or WebP file.");
        var info = codec.Info;
        if (info.Width < 1 || info.Height < 1 || (long)info.Width * info.Height > 24_000_000)
            throw new InvalidDataException("Choose an image with at most 24 megapixels.");
        var region = new SKRectI(0, 0, info.Width, info.Height);
        if (args.TryGetProperty("region", out var crop))
        {
            if (crop.ValueKind != JsonValueKind.Array || crop.GetArrayLength() != 4 ||
                crop.EnumerateArray().Any(n => n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out _)))
                throw new ArgumentException("Supply [x1, y1, x2, y2] in original image pixels.");
            region = new SKRectI(crop[0].GetInt32(), crop[1].GetInt32(), crop[2].GetInt32(), crop[3].GetInt32());
            if (region.Left < 0 || region.Top < 0 || region.Right > info.Width || region.Bottom > info.Height ||
                region.Left >= region.Right || region.Top >= region.Bottom)
                throw new ArgumentException("The requested region must be inside the image.");
        }

        token.ThrowIfCancellationRequested();
        using var source = SKBitmap.Decode(codec) ?? throw new InvalidDataException("The image could not be decoded.");
        var scale = Math.Min(1d, (double)MaxDimension / Math.Max(region.Width, region.Height));
        int width = Math.Max(1, (int)Math.Round(region.Width * scale)), height = Math.Max(1, (int)Math.Round(region.Height * scale));
        using var converted = new SKBitmap(width, height);
        using var canvas = new SKCanvas(converted);
        canvas.Clear(SKColors.White);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, region, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear));
        canvas.Flush();

        // Re-encoding removes EXIF, comments, unused animation frames and unrelated bytes after the image.
        token.ThrowIfCancellationRequested();
        var png = codec.EncodedFormat == SKEncodedImageFormat.Png;
        using var encoded = converted.Encode(png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, 90);
        using var fallback = png && encoded.Size > MaxInput ? converted.Encode(SKEncodedImageFormat.Jpeg, 90) : null;
        var payload = fallback ?? encoded;
        if (payload.Size > MaxInput)
            throw new InvalidDataException("The image is too large to attach. Try a smaller region.");
        var mediaType = png && fallback == null ? "image/png" : "image/jpeg";
        var summary = new { image_url = scope.Relative(path), question, original_width = info.Width, original_height = info.Height, width, height };
        var attachment = new ChatAttachment(Path.GetFileName(path), mediaType, Convert.ToBase64String(payload.AsSpan()));
        return new ToolResult(JsonSerializer.Serialize(summary), Attachments: [attachment]);
    }
}
