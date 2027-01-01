using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Speech;

namespace Hermes.Messaging;

internal sealed record TranscriptionRoute(SpeechOptions Options)
{
    // Do not upload a queued note to a different provider after restarting.
    internal string Id { get; } = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Options)));
}

internal sealed partial class AdapterSettings
{
    internal TranscriptionRoute? VoiceRoute { get; init; }

    internal static bool VoiceEnabled(Func<string, string?> read) =>
        !string.IsNullOrWhiteSpace(read("TELEGRAM_BOT_TOKEN")) &&
        string.Equals(read("TELEGRAM_TRANSCRIBE_VOICE")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static TranscriptionRoute? VoiceSettings(Func<string, string?> read, SpeechOptions? transcription)
    {
        if (!VoiceEnabled(read))
        {
            if (read("TELEGRAM_TRANSCRIBE_VOICE")?.Trim().ToLowerInvariant() is not (null or "" or "false"))
                throw new InvalidOperationException("Set TELEGRAM_TRANSCRIBE_VOICE to true or false.");
            return null;
        }
        if (transcription == null)
            throw new InvalidOperationException("Configure transcription for this profile or unset TELEGRAM_TRANSCRIBE_VOICE.");
        transcription.Validate(synthesis: false);
        if (!string.IsNullOrEmpty(transcription.KeyVariable))
        {
            if (transcription.KeyVariable.StartsWith("HERMES_REPORT_", StringComparison.OrdinalIgnoreCase) ||
                transcription.KeyVariable.ToUpperInvariant() is "TELEGRAM_BOT_TOKEN" or "SLACK_BOT_TOKEN" or "SLACK_APP_TOKEN"
                or "DISCORD_BOT_TOKEN" or "MATRIX_ACCESS_TOKEN" or "MATTERMOST_TOKEN" or "HERMES_WHATSAPP_BRIDGE_TOKEN" or "EMAIL_PASSWORD")
                throw new InvalidOperationException("Choose a separate credential for transcription.");
            string? key = read(transcription.KeyVariable)?.Trim();
            if (key is not { Length: > 0 and <= 8192 } || !ValidHeader(key))
                throw new InvalidOperationException("Set the transcription provider key before enabling Telegram voice notes.");
        }
        return new(transcription);
    }
}

// The journal holds a file reference only until the turn finishes. Never store
// audio, download URLs, bot credentials or transcription settings in an event.
internal sealed record TelegramVoice(string FileId, string UniqueId, long? Size, string RouteId)
{
    internal const int MaxBytes = 20 * 1024 * 1024;

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 1024 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=');

    internal static bool ValidSize(JsonElement file) => file.Field("file_size").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        || file.Number("file_size") is > 0 and <= MaxBytes;

    internal static TelegramVoice? Parse(JsonElement voice, string route)
    {
        string? file = voice.Text("file_id");
        string? unique = voice.Text("file_unique_id");
        if (!ValidId(file) || !ValidId(unique) || !ValidSize(voice) || voice.Number("duration") is not >= 0)
            return null;
        return new(file!, unique!, voice.Number("file_size"), route);
    }

    public override string ToString() => "Telegram voice note";
}

internal sealed partial class TelegramAdapter
{
    [GeneratedRegex(@"^voice/[A-Za-z0-9_-]{1,256}\.(?:oga|ogg|opus|mp3|m4a)\z", RegexOptions.CultureInvariant)]
    private static partial Regex VoicePath();

    internal async Task<IncomingMessage?> TranscribeAsync(IncomingMessage message, CancellationToken token, Func<bool>? isPaused = null)
    {
        // This runs after the inbox receipt is claimed and permissions are rechecked.
        if (message.Voice is not { } note || !Settings.Permits(message, BotId) ||
            Settings.VoiceRoute is not { } route || speech == null)
            throw new InvalidOperationException("Telegram voice notes are unavailable.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        if (MessagingHost.DispatchPaused(isPaused)) return null;
        var file = await CallAsync("getFile", new { file_id = note.FileId }, deadline.Token).ConfigureAwait(false);
        if (file.Text("file_unique_id") != note.UniqueId || !TelegramVoice.ValidSize(file) ||
            note.Size != null && file.Number("file_size") is long declared && declared != note.Size ||
            file.Text("file_path") is not { } path || !VoicePath().IsMatch(path))
            throw new InvalidDataException("Unexpected Telegram voice file.");

        // Only accept the cloud Bot API's relative voice path. Never follow a
        // user-supplied URL, read a local path, or forward bot authentication.
        if (MessagingHost.DispatchPaused(isPaused)) return null;
        using var response = await Client.GetAsync($"https://api.telegram.org/file/bot{Settings.Token}/{path}",
            HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        long? expected = file.Number("file_size") ?? note.Size;
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is long length && (length is <= 0 or > TelegramVoice.MaxBytes ||
                expected != null && length != expected))
            throw new InvalidDataException("Telegram voice download failed.");

        await response.Content.LoadIntoBufferAsync(expected ?? TelegramVoice.MaxBytes, deadline.Token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        if (expected != null && expected != stream.Length)
            throw new InvalidDataException("Incomplete Telegram recording.");
        if (MessagingHost.DispatchPaused(isPaused)) return null;
        string transcript = await speech.TranscribeAsync(route.Options, Path.GetFileName(path), stream, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(transcript) || transcript.Contains('\0') ||
            TransferControl.Reserved(transcript) || PlatformControls.Reserved(transcript) || AddressedControl(transcript))
            throw new InvalidDataException("Empty Telegram transcript.");
        string text = message.Text.Length == 0 ? transcript : message.Text + "\n\n" + transcript;
        return message with { Voice = null, Text = text };
    }
}
