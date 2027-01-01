using System.Text;
using Hermes.Core;
using Hermes.Documents;

namespace Hermes.Application;

public static class Attachments
{
    public const int Limit = 5;
    public const int MaxFileBytes = 5 * 1024 * 1024;
    public const int MaxTextBytes = 256 * 1024;

    public static async Task<ChatAttachment> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        return await ReadAsync(Path.GetFileName(path), file, cancellationToken);
    }

    public static async Task<ChatAttachment> ReadAsync(string name, Stream file, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (await file.ReadAsync(chunk, cancellationToken) is var length && length > 0)
        {
            if (buffer.Length + length > MaxFileBytes) throw new InvalidDataException("Each attachment must be 5 MiB or smaller.");
            buffer.Write(chunk, 0, length);
        }
        var data = buffer.ToArray();
        var type = MediaType(data);
        if (type == "text/plain")
        {
            var extracted = await Task.Run(() => DocumentText.Read(name, data, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (extracted != null)
            {
                if (Encoding.UTF8.GetByteCount(extracted) > MaxTextBytes)
                    throw new InvalidDataException("This document contains more than 256 KiB of text. Choose a smaller excerpt.");
                data = Encoding.UTF8.GetBytes(extracted);
            }
            if (data.Length > MaxTextBytes || data.Contains((byte)0))
                throw new InvalidDataException("Choose a supported image or UTF-8 text file up to 256 KiB.");
            try { new UTF8Encoding(false, true).GetCharCount(data); }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("Choose a PNG, JPEG, GIF, WebP or UTF-8 text file.");
            }
        }
        return new(Path.GetFileName(name), type, Convert.ToBase64String(data));
    }

    public static string MediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 80, 78, 71, 13, 10, 26, 10])) return "image/png";
        if (bytes.StartsWith((ReadOnlySpan<byte>)[255, 216, 255])) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return "image/webp";
        return "text/plain";
    }
}
