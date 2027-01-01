using SkiaSharp;

namespace Hermes.Images;

internal sealed record ImagePayload(byte[] Png, int Width, int Height)
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxPixels = 4 * 1024 * 1024;

    internal static ImagePayload Decode(byte[] bytes, CancellationToken token, bool pngOnly = false) =>
        Decode(bytes, token, pngOnly, attachment: false);

    internal static ImagePayload DecodeAttachment(byte[] bytes, CancellationToken token) =>
        Decode(bytes, token, pngOnly: false, attachment: true);

    private static ImagePayload Decode(byte[] bytes, CancellationToken token, bool pngOnly, bool attachment)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 12 or > MaxBytes)
            throw new InvalidDataException("Invalid image length.");
        var signature = bytes.AsSpan(0, 12);
        var png = signature.StartsWith((ReadOnlySpan<byte>)[0x89, 80, 78, 71, 13, 10, 26, 10]);
        var jpeg = signature.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]);
        var webp = signature.StartsWith("RIFF"u8) && signature[8..].SequenceEqual("WEBP"u8);
        var gif = attachment && (signature.StartsWith("GIF87a"u8) || signature.StartsWith("GIF89a"u8));
        if (!png && (pngOnly || !jpeg && !webp && !gif))
            throw new InvalidDataException("Unsupported image format.");
        if (attachment && (png || webp)) StaticImage.CheckChunks(bytes, webp, token);

        using var source = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(source) ?? throw new InvalidDataException("Invalid image header.");
        var info = codec.Info;
        if (gif ? codec.EncodedFormat != SKEncodedImageFormat.Gif :
            codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp))
            throw new InvalidDataException("Unsupported image format.");
        // Skia reports zero for some single-image codecs. GIF supplies an explicit frame count.
        if (info.Width is < 1 or > 4096 || info.Height is < 1 or > 4096 ||
            (long)info.Width * info.Height > MaxPixels || (gif ? codec.FrameCount != 1 : codec.FrameCount > 1))
            throw new InvalidDataException("Invalid image dimensions or frame count.");

        var rgba = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888,
            info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
        using var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(rgba) || codec.GetPixels(rgba, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("Incomplete image data.");
        token.ThrowIfCancellationRequested();
        // Keep only decoded pixels. Do not retain prompts, EXIF, provider metadata, or bytes after the image.
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded == null || encoded.Size is <= 0 or > MaxBytes)
            throw new InvalidDataException("The normalized image exceeds the storage limit.");
        return new ImagePayload(encoded.ToArray(), info.Width, info.Height);
    }
}
