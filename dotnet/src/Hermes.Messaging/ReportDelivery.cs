using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hermes.Messaging;

/// <summary>A public, credential-free description for operator review. Only the alias and fingerprint need storing.</summary>
public sealed record ReportDestination(string Profile, string Alias, string Platform, string Address, string Fingerprint);

/// <summary>Ambiguous includes partial delivery. Never automatically repeat an unsuccessful delivery.</summary>
public sealed record ReportDeliveryResult(bool Sent, bool Ambiguous, string? Error);

/// <summary>Send-only named destinations, independent of the interactive messaging host and its credentials.</summary>
public static class ReportDelivery
{
    private const string Variable = "HERMES_REPORT_DESTINATIONS";
    private const string Invalid = "Check HERMES_REPORT_DESTINATIONS for invalid or duplicate entries.";
    private const string Changed = "The report destination changed. Review it before running this routine again.";
    private const string Missing = "The report destination is unavailable for this profile.";
    private const string Unconfirmed = "Delivery may be incomplete. Check the destination before sending again.";

    public static IReadOnlyList<ReportDestination> Destinations(string profile) =>
        Destinations(profile, Environment.GetEnvironmentVariable);

    internal static IReadOnlyList<ReportDestination> Destinations(string profile, Func<string, string?> read) =>
        Load(profile, null, read).Select(t => t.Public).OrderBy(d => d.Alias, StringComparer.Ordinal).ToArray();

    /// <summary>Check the profile, exact address, bot identity and access policy without making a network request.</summary>
    public static ReportDestination Resolve(string profile, string alias, string? expectedFingerprint = null) =>
        Find(profile, alias, expectedFingerprint, Environment.GetEnvironmentVariable).Public;

    internal static ReportDestination Resolve(string profile, string alias, string? expectedFingerprint, Func<string, string?> read) =>
        Find(profile, alias, expectedFingerprint, read).Public;

    public static async Task<ReportDeliveryResult> SendAsync(string profile, string alias, string expectedFingerprint,
        string text, CancellationToken cancellationToken = default)
    {
        using var http = MessagingHost.CreateClient(local: false);
        return await SendAsync(profile, alias, expectedFingerprint, text, Environment.GetEnvironmentVariable, http, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<ReportDeliveryResult> SendAsync(string profile, string alias, string expectedFingerprint,
        string text, Func<string, string?> read, HttpClient http, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(expectedFingerprint))
            return new(false, false, Changed);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100_000 || text.Contains('\0'))
            return new(false, false, "Choose a nonempty text report up to 100,000 characters.");

        Target target;
        try { target = Find(profile, alias, expectedFingerprint, read); }
        catch (InvalidOperationException) { return new(false, false, "Review the report destination, allowlist and credentials."); }
        if (text.Contains(target.Token, StringComparison.Ordinal))
            return new(false, false, "The report contains a delivery credential.");

        // Separate adapter and HTTP client for each call. There is no listener,
        // conversation lookup, origin inference or fallback to another channel.
        var attempt = new ReportAttempt(target.Public.Platform, target.Chat, target.Thread, () =>
        {
            var current = Find(profile, alias, expectedFingerprint, read);
            if (current.Token != target.Token)
                throw new ConfigurationFailure();
        });
        var settings = new AdapterSettings
        {
            Platform = target.Public.Platform, Server = target.Server, Token = target.Token,
            Users = [], Channels = [target.Chat], Report = attempt
        };
        PlatformAdapter adapter = settings.Platform switch
        {
            "telegram" => new TelegramAdapter(settings, http),
            "discord" => new DiscordAdapter(settings, http),
            "slack" => new SlackAdapter(settings, http),
            "matrix" => new MatrixAdapter(settings, http, null),
            "mattermost" => new MattermostAdapter(settings, http),
            _ => throw new InvalidOperationException(Invalid)
        };
        try
        {
            await adapter.IdentifyAsync(token).ConfigureAwait(false);
            if (adapter.BotId != target.Server?.AbsoluteUri + target.Account)
                return new(false, false, "The authenticated account does not match the approved report destination.");
            var envelope = new IncomingMessage(settings.Platform, adapter.BotId, "", target.Chat, target.Thread, "", "", false, false);
            await adapter.SendAsync(envelope, text, token).ConfigureAwait(false);
            return attempt.Confirmed ? new(true, false, null) : new(false, true, Unconfirmed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // HTTP errors may contain tokens or a copy of the report. Never
            // persist the exception. Cancellation after a write is uncertain.
            if (attempt.Dispatched)
                return new(false, true, Unconfirmed);
            token.ThrowIfCancellationRequested();
            return new(false, false, "Report not delivered. Check the destination, account and service access.");
        }
    }

    private static Target Find(string profile, string alias, string? expectedFingerprint, Func<string, string?> read)
    {
        if (!ValidName(alias, 48))
            throw new InvalidOperationException(Missing);
        var target = Load(profile, alias, read).SingleOrDefault() ?? throw new InvalidOperationException(Missing);
        if (expectedFingerprint != null && target.Public.Fingerprint != expectedFingerprint)
            throw new InvalidOperationException(Changed);
        return target;
    }

    private static bool ValidName(string? name, int maximum) => !string.IsNullOrEmpty(name) &&
        name.Length <= maximum && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static IEnumerable<Target> Load(string profile, string? selected, Func<string, string?> read)
    {
        if (!ValidName(profile, 64))
            throw new InvalidOperationException(Missing);
        var json = read(Variable);
        if (string.IsNullOrWhiteSpace(json))
            return [];
        if (json.Length > 64 * 1024)
            throw new InvalidOperationException(Invalid);
        JsonElement list;
        try { list = JsonElement.Parse(json, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false }); }
        catch (JsonException) { throw new InvalidOperationException(Invalid); }
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 256)
            throw new InvalidOperationException(Invalid);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new List<Target>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.Text("profile") is not { } owner || !ValidName(owner, 64))
                throw new InvalidOperationException(Invalid);
            if (owner != profile)
                continue;
            if (item.Text("alias") is not { } alias || !ValidName(alias, 48) || !names.Add(alias))
                throw new InvalidOperationException(Invalid);
            if (selected != null && alias != selected)
                continue;
            if (item.EnumerateObject().Any(field =>
                field.Name is not ("profile" or "alias" or "platform" or "chat" or "thread" or "account") ||
                field.Value.ValueKind != JsonValueKind.String))
                throw new InvalidOperationException(Invalid);
            targets.Add(Parse(profile, alias, item, read));
        }
        return targets;
    }

    // Only fixed, platform-specific variable names can supply credentials or
    // endpoints. The JSON map cannot nominate secret variables or custom URLs.
    private static Target Parse(string profile, string alias, JsonElement item, Func<string, string?> read)
    {
        string? platform = item.Text("platform");
        string? chat = item.Text("chat");
        string? thread = item.Text("thread");
        string? account = item.Text("account");
        if (platform is not ("telegram" or "discord" or "slack" or "matrix" or "mattermost") ||
            chat == null || !ValidChat(platform, chat) || account == null || !ValidAccount(platform, account) ||
            thread != null && !ValidThread(platform, chat, thread))
            throw new InvalidOperationException(Invalid);

        string prefix = "HERMES_REPORT_" + platform.ToUpperInvariant();
        string? token = read(prefix + "_TOKEN")?.Trim();
        if (token is not { Length: > 0 and <= 8192 } || !AdapterSettings.ValidHeader(token) ||
            platform == "telegram" && (!AdapterSettings.ValidTelegramToken(token) || !token.StartsWith(account + ":", StringComparison.Ordinal)))
            throw new InvalidOperationException("Set a dedicated report token for the selected bot account.");
        var allowed = (read(prefix + "_ALLOWED_CHATS") ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (allowed.Any(id => !ValidChat(platform, id)) || !allowed.Contains(chat, StringComparer.Ordinal))
            throw new InvalidOperationException("The selected report chat must be explicitly allowlisted.");

        Uri? server = null;
        if (platform is "matrix" or "mattermost")
        {
            string? address = read(prefix + "_URL")?.Trim();
            if (address is not { Length: > 0 and <= 2048 } || !Uri.TryCreate(address, UriKind.Absolute, out server) ||
                server.Scheme != "https" || server.Host.Length == 0 || server.UserInfo.Length != 0 ||
                server.AbsolutePath != "/" || server.Query.Length != 0 || server.Fragment.Length != 0 ||
                !string.Equals(address.TrimEnd('/'), server.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Set the report server to an HTTPS origin without a path, credentials, query or fragment.");
        }
        string display = chat + (thread == null ? "" : " · thread " + thread) + " · account " + account +
            (server == null ? "" : " · " + server.GetLeftPart(UriPartial.Authority));
        string?[] identity = [profile, alias, platform, account, chat, thread, server?.AbsoluteUri];
        string fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
        return new Target(new(profile, alias, platform, display, fingerprint), chat, thread, account, token, server);
    }

    private static bool PositiveId(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 && value[0] != '0';

    private static bool ValidChat(string platform, string id) => platform switch
    {
        "telegram" => PositiveId(id.StartsWith('-') ? id[1..] : id),
        "matrix" => MatrixId(id, '!'),
        _ => AdapterSettings.ValidId(platform, id, true)
    };

    private static bool ValidAccount(string platform, string id) => platform switch
    {
        "telegram" => PositiveId(id),
        "slack" => id.Split('/') is [var team, var bot] && team.Length is >= 2 and <= 64 && team[0] == 'T' &&
            team.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)) && AdapterSettings.ValidId(platform, bot, false),
        "matrix" => MatrixId(id, '@'),
        _ => AdapterSettings.ValidId(platform, id, false)
    };

    private static bool ValidThread(string platform, string chat, string thread) => platform switch
    {
        "telegram" => chat.StartsWith('-') && PositiveId(thread),
        "slack" => Regex.IsMatch(thread, @"\A[1-9][0-9]{0,15}\.[0-9]{6}\z"),
        "mattermost" => AdapterSettings.ValidId(platform, thread, true),
        _ => false
    };

    private static bool MatrixId(string id, char prefix) =>
        id.Length is >= 2 and <= 255 && id[0] == prefix && id[^1] != ':' &&
        (prefix == '!' || id.IndexOf(':') > 1) &&
        id[1..].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+' or '=' or ':');

    private sealed class Target(ReportDestination description, string chat, string? thread, string account, string token, Uri? server)
    {
        internal ReportDestination Public => description;
        internal string Chat => chat;
        internal string? Thread => thread;
        internal string Account => account;
        internal string Token => token;
        internal Uri? Server => server;
    }
}

/// <summary>Tracks the uncertainty window separately from identity and Matrix encryption checks.</summary>
internal sealed class ReportAttempt(string platform, string chat, string? thread, Action revalidate)
{
    internal bool Dispatched { get; private set; }
    internal bool Confirmed { get; private set; }

    internal void BeforeWrite(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        revalidate();
        Dispatched = true;
    }

    internal void Rejected() => Dispatched = Confirmed;

    internal void Confirm(JsonElement result)
    {
        if (platform is "telegram" or "slack" && result.Field("ok").ValueKind == JsonValueKind.False)
        {
            Rejected();
            throw new ConfigurationFailure();
        }
        var telegram = result.Field("result");
        bool valid = platform switch
        {
            "telegram" => result.True("ok") && telegram.Number("message_id") > 0 &&
                telegram.Field("chat").Number("id")?.ToString(CultureInfo.InvariantCulture) == chat &&
                (thread == null || telegram.Number("message_thread_id")?.ToString(CultureInfo.InvariantCulture) == thread),
            "discord" => result.Text("id") is { Length: > 0 } && result.Text("channel_id") == chat,
            "slack" => result.True("ok") && result.Text("channel") == chat && result.Text("ts") is { Length: > 0 } &&
                (thread == null || result.Field("message").Text("thread_ts") == thread),
            "matrix" => result.Text("event_id") is { Length: > 1 } id && id.StartsWith('$'),
            "mattermost" => result.Text("id") is { Length: > 0 } && result.Text("channel_id") == chat &&
                (thread == null || result.Text("root_id") == thread),
            _ => false
        };
        if (!valid)
            throw new HttpRequestException("Missing delivery receipt.");
        Confirmed = true;
    }
}
