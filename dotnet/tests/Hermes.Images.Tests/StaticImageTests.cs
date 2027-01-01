using System.Buffers.Binary;
using System.Text;
using SkiaSharp;

namespace Hermes.Images.Tests;

public sealed class StaticImageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static byte[] Png => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    private static byte[] Gif => Convert.FromHexString("47494638396101000100800000000000ffffff2c00000000010001000002024401003b");

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Webp)]
    [InlineData(SKEncodedImageFormat.Gif)]
    public void StaticImageDecodeNormalizesSinglePixelAndStripsTrailer(SKEncodedImageFormat format)
    {
        using var bitmap = SKBitmap.Decode(Png);
        using var encoded = format == SKEncodedImageFormat.Gif ? null : bitmap.Encode(format, 90);
        byte[] source = encoded?.ToArray() ?? Gif;
        var picture = ImagePayload.DecodeAttachment([.. source, .. "untrusted trailer"u8], Token);
        Assert.Equal(1, picture.Width);
        Assert.Equal(1, picture.Height);
        Assert.True(picture.Png.AsSpan().StartsWith(Png.AsSpan(0, 8)));
        Assert.DoesNotContain("untrusted trailer", Encoding.UTF8.GetString(picture.Png));
    }

    [Fact]
    public void StaticImageGifSupportIsOptInAndNeverTakesTheFirstFrameOfAnAnimation()
    {
        var gif = Gif;
        Assert.Throws<InvalidDataException>(() => ImagePayload.Decode(gif, Token));
        Assert.Throws<InvalidDataException>(() => ImagePayload.Decode(gif, Token, pngOnly: true));
        byte[] two = [.. gif[..^1], .. gif[19..]];
        Assert.Throws<InvalidDataException>(() => ImagePayload.DecodeAttachment(two, Token));
    }

    [Theory]
    [InlineData("acTL")]
    [InlineData("fcTL")]
    [InlineData("fdAT")]
    public void StaticImageRejectsAnimationChunksEvenWhenAPngDecoderMayIgnoreThem(string kind)
    {
        var png = Png;
        byte[] marker = [0, 0, 0, 0, .. Encoding.ASCII.GetBytes(kind), 0, 0, 0, 0];
        byte[] animated = [.. png[..33], .. marker, .. png[33..]];
        var error = Assert.Throws<InvalidDataException>(() => ImagePayload.DecodeAttachment(animated, Token));
        Assert.Contains("non-animated", error.Message);
    }

    [Theory]
    [InlineData("VP8X")]
    [InlineData("ANIM")]
    [InlineData("ANMF")]
    public void StaticImageRejectsWebPAnimationFlagsAndChunks(string kind)
    {
        byte[] animated = [.. "RIFF"u8, 22, 0, 0, 0, .. "WEBP"u8, .. Encoding.ASCII.GetBytes(kind),
            10, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var error = Assert.Throws<InvalidDataException>(() => ImagePayload.DecodeAttachment(animated, Token));
        Assert.Contains("non-animated", error.Message);
    }

    [Fact]
    public void StaticImageChecksCompleteChunksWithoutMatchingArbitraryPixelData()
    {
        var png = Png;
        byte[] ancillary = [0, 0, 0, 4, .. "tEXTacTL"u8, 0, 0, 0, 0];
        byte[] single = [.. png[..33], .. ancillary, .. png[33..]];
        StaticImage.CheckChunks(single, false, Token);
        Assert.Throws<InvalidDataException>(() => ImagePayload.DecodeAttachment(png[..^1], Token));
        BinaryPrimitives.WriteUInt32BigEndian(single.AsSpan(33), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => ImagePayload.DecodeAttachment(single, Token));
        byte[] missingPad = [.. "RIFF"u8, 13, 0, 0, 0, .. "WEBPVP8 "u8, 1, 0, 0, 0, 0];
        Assert.Throws<InvalidDataException>(() => ImagePayload.DecodeAttachment(missingPad, Token));
    }

    [Theory]
    [InlineData(4097, 1)]
    [InlineData(1, 4097)]
    [InlineData(2049, 2048)]
    public void StaticImageRejectsExcessiveDimensionsOrPixelCount(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.White);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        Assert.Throws<InvalidDataException>(() => ImagePayload.DecodeAttachment(encoded.ToArray(), Token));
    }
}
