using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Speech;

namespace Hermes.Messaging;

/// <summary>Identifiers come from the authenticated platform envelope, never from message text.</summary>
public sealed record IncomingMessage(
    string Platform,
    string BotId,
    string SenderId,
    string ChatId,
    string? ThreadId,
    string EventId,
    string Text,
    bool Direct,
    bool Mentioned)
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal TelegramVoice? Voice { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? EmailSubject { get; init; }

    // Capture the preference at admission. A later toggle must not change a waiting reply.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool ShowFooter { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? TransferProof { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal long? TransferSentAt { get; init; }

    // Loaded at dispatch so earlier queued style changes have taken effect.
    [JsonIgnore]
    public string? Personality { get; init; }

    [JsonIgnore]
    public MessagingModelSelection? Model { get; init; }

    [JsonIgnore]
    public string ScopeId => Digest(Platform, BotId, SenderId, ChatId, ThreadId);
    [JsonIgnore]
    internal string Receipt => Digest(Platform, BotId, ChatId, EventId);

    internal static string Digest(params string?[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)).AsSpan(0, 16));

    public override string ToString() => $"{Platform} {(Direct ? "direct" : "channel")} message";
}

internal sealed partial class AdapterSettings
{
    internal required string Platform { get; init; }
    internal required string Token { get; init; }
    internal string? AppToken { get; init; }
    internal Uri? Server { get; init; }
    internal ReportAttempt? Report { get; init; }
    internal bool StartThreads { get; init; }
    internal Func<string, string?>? TransferCredentials { get; init; }
    internal required HashSet<string> Users { get; init; }
    internal required HashSet<string> Channels { get; init; }

    internal static IReadOnlyList<AdapterSettings> Load(Func<string, string?> read, SpeechOptions? transcription = null)
    {
        MessagingModels.Validate(read);
        var settings = new List<AdapterSettings>();
        foreach (string platform in new[] { "telegram", "discord", "slack", "matrix", "mattermost" })
        {
            string key = platform.ToUpperInvariant();
            string tokenKey = platform switch
            {
                "matrix" => "MATRIX_ACCESS_TOKEN",
                "mattermost" => "MATTERMOST_TOKEN",
                _ => key + "_BOT_TOKEN"
            };
            if (read(tokenKey)?.Trim() is not { Length: > 0 } token)
                continue;
            if (!ValidHeader(token) ||
                platform == "telegram" && !ValidTelegramToken(token))
                throw new InvalidOperationException($"Check the format of {tokenKey}.");
            var users = List(key + "_ALLOWED_USERS", false);
            var channels = List(platform == "matrix" ? "MATRIX_ALLOWED_ROOMS" : key + "_ALLOWED_CHANNELS", true);
            string? appToken = platform == "slack" ? read("SLACK_APP_TOKEN")?.Trim() : null;
            if (platform == "slack" && (string.IsNullOrEmpty(appToken) || !ValidHeader(appToken)))
                throw new InvalidOperationException("Set SLACK_APP_TOKEN to connect using Socket Mode.");
            Uri? server = platform switch
            {
                "matrix" => ServerUrl("MATRIX_HOMESERVER"),
                "mattermost" => ServerUrl("MATTERMOST_URL"),
                _ => null
            };
            if (platform == "matrix" &&
                (read("MATRIX_E2EE_MODE")?.Trim().ToLowerInvariant() is not (null or "" or "off") ||
                 read("MATRIX_ENCRYPTION")?.Trim().ToLowerInvariant() is not (null or "" or "off" or "false" or "0" or "no")))
                throw new InvalidOperationException("Matrix supports unencrypted rooms only. Check MATRIX_E2EE_MODE and MATRIX_ENCRYPTION.");
            string? mode = platform == "mattermost" ? read("MATTERMOST_REPLY_MODE")?.Trim().ToLowerInvariant() : null;
            if (mode is not (null or "" or "off" or "thread"))
                throw new InvalidOperationException("Set MATTERMOST_REPLY_MODE to off or thread.");
            settings.Add(new AdapterSettings
            {
                Platform = platform, Token = token, AppToken = appToken, Users = users, Channels = channels,
                TransferCredentials = platform == "telegram" ? read : null,
                VoiceRoute = platform == "telegram" ? VoiceSettings(read, transcription) : null,
                Server = server, StartThreads = mode == "thread"
            });

            Uri ServerUrl(string variable)
            {
                if (!Uri.TryCreate(read(variable)?.Trim(), UriKind.Absolute, out var url) ||
                    url.Scheme != "https" || url.Host.Length == 0 || url.UserInfo.Length != 0 ||
                    url.Query.Length != 0 || url.Fragment.Length != 0)
                    throw new InvalidOperationException($"Set {variable} to an HTTPS server URL without credentials, query or fragment.");
                return new Uri(url.AbsoluteUri.TrimEnd('/') + "/");
            }

            HashSet<string> List(string variable, bool channel)
            {
                var values = (read(variable) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.Ordinal);
                if ((!channel || platform == "matrix") && values.Count == 0 || values.Any(id => !ValidId(platform, id, channel)))
                    throw new InvalidOperationException($"Set {variable} to exact, comma-separated IDs. Wildcards are not allowed.");
                return values;
            }
        }
        AddBridges(settings, read);
        AddEmail(settings, read);
        return settings;
    }

    internal static bool ValidId(string platform, string id, bool channel) => platform switch
    {
        "matrix" => id.Length is >= 2 and <= 255 && !id.Any(c => c is '*' or '/' or '?' or '#' || char.IsWhiteSpace(c) || char.IsControl(c))
            && (channel ? id[0] == '!' : id[0] == '@' && id.IndexOf(':') > 1 && id[^1] != ':'),
        "mattermost" => id.Length == 26 && id.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch)),
        "slack" => id.Length is >= 2 and <= 64 && (channel ? id[0] is 'C' or 'G' : id[0] is 'U' or 'W')
            && id.All(ch => char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch)),
        "telegram" when channel => long.TryParse(id, out long peer) && peer < 0,
        _ => id.Length is >= 1 and <= 20 && id[0] != '0' && id.All(char.IsAsciiDigit)
    };

    internal static bool ValidHeader(string value) => value.All(c => c is >= '!' and <= '~');

    internal static bool ValidTelegramToken(string token)
    {
        int split = token.IndexOf(':');
        return split > 0 && split < token.Length - 1 && token[..split].All(char.IsAsciiDigit) &&
            token[(split + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }

    internal bool Permits(IncomingMessage message, string botId) =>
        message.Platform == Platform && message.BotId == botId && Users.Contains(message.SenderId)
        && (Platform != "email" || Email != null && Email.Identity == botId && message.Direct &&
            message.ChatId == message.SenderId && message.SenderId != Email.Address && EmailMessage.ValidId(message.EventId) &&
            EmailMessage.ValidId(message.ThreadId) && EmailMessage.ValidSubject(message.EmailSubject))
        && message.EventId.Length > 0 && message.ChatId.Length > 0
        && (message.Voice is { } voice ? VoiceRoute != null && voice.RouteId == VoiceRoute.Id : !string.IsNullOrWhiteSpace(message.Text))
        && (message.Direct ? DirectEnabled : message.Mentioned && Channels.Contains(message.ChatId));
}
