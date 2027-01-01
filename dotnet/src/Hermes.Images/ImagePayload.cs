using SkiaSharp;

namespace Hermes.Images;

internal sealed record ImagePayload(byte[] Png, int Width, int Height)
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxPixels = 4 * 1024 * 1024;

    internal static ImagePayload Decode(byte[] bytes, CancellationToken token, bool pngOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 12 or > MaxBytes)
            throw new InvalidDataException("Invalid image length.");
        var signature = bytes.AsSpan(0, 12);
        var png = signature.StartsWith((ReadOnlySpan<byte>)[0x89, 80, 78, 71, 13, 10, 26, 10]);
        var jpeg = signature.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]);
        var webp = signature.StartsWith("RIFF"u8) && signature[8..].SequenceEqual("WEBP"u8);
        if (!png && (pngOnly || !jpeg && !webp))
            throw new InvalidDataException("Unsupported image format.");

        using var source = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(source) ?? throw new InvalidDataException("Invalid image header.");
        var info = codec.Info;
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp) ||
            info.Width is < 1 or > 4096 || info.Height is < 1 or > 4096 ||
            (long)info.Width * info.Height > MaxPixels || codec.FrameCount > 1)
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
