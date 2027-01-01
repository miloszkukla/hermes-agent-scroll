using System.Text;
using Hermes.Application;
using Hermes.Core;
using Hermes.Images;
using Hermes.Storage;

namespace Hermes.Cli;

// Clipboard access is explicit and local. No OSC escape sequences or terminal queries.
internal sealed partial class TerminalClipboard
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);
    private readonly string? _fixture;
    private readonly Func<string, string?> _environment = Environment.GetEnvironmentVariable;

    internal TerminalClipboard() { }

    private TerminalClipboard(string helper, string display, string? authority, TimeSpan? timeout)
    {
        _fixture = helper;
        _environment = name => name switch { "DISPLAY" => display, "XAUTHORITY" => authority, _ => null };
        if (timeout != null) _timeout = timeout.Value;
    }

    // Only accessible to the test assembly. Neither user input nor an environment variable selects a helper.
    internal static TerminalClipboard ForX11Fixture(string helper, string display, string? authority = null,
        TimeSpan? timeout = null) => new(helper, display, authority, timeout);

    internal static bool Remote(Func<string, string?> read)
    {
        foreach (string key in new[] { "SSH_CONNECTION", "SSH_CLIENT", "SSH_TTY", "MOSH_CONNECTION",
            "REMOTEHOST", "WSL_INTEROP", "WSL_DISTRO_NAME" })
            if (!string.IsNullOrEmpty(read(key))) return true;
        return read("XDG_SESSION_REMOTE") is { Length: > 0 } remote && remote.ToLowerInvariant() is not ("0" or "no" or "false");
    }

    internal async Task WriteAsync(string text, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0') || text.Length > CopyResponse.MaxTextBytes ||
            Utf8.GetByteCount(text) > CopyResponse.MaxTextBytes)
            throw new InvalidDataException("This response cannot be copied as clipboard text.");
        await ExchangeAsync(text, token);
    }

    internal async Task<ChatAttachment> ReadAsync(CancellationToken token)
    {
        var bytes = await ExchangeAsync(null, token);
        if (bytes is not { Length: > 0 and <= Attachments.MaxFileBytes })
            throw new InvalidDataException("Copy a PNG image of at most 5 MiB first.");
        var image = ImagePayload.Decode(bytes, token, pngOnly: true);
        if (image.Png.Length > Attachments.MaxFileBytes)
            throw new InvalidDataException("The decoded image exceeds the 5 MiB attachment limit.");
        token.ThrowIfCancellationRequested();
        return new("clipboard.png", "image/png", Convert.ToBase64String(image.Png));
    }

    private async Task<byte[]?> ExchangeAsync(string? text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Remote(_environment))
            throw new InvalidOperationException("Clipboard commands require a local terminal without remote forwarding.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(_timeout);
        try
        {
            if (OperatingSystem.IsLinux()) return await LinuxAsync(text, limit.Token);
            if (_fixture == null && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
                return await NativeAsync(text, limit.Token);
            throw new PlatformNotSupportedException();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested)
                throw new InvalidOperationException("Clipboard timed out. Check the local clipboard before retrying.");
            throw new InvalidOperationException(text == null
                ? "No local clipboard PNG available. Use /attach PATH to choose a file."
                : "Local clipboard unavailable. Check your desktop session and clipboard support.");
        }
    }
}
