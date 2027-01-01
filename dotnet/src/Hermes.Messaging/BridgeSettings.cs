using System.Globalization;
using System.Text.RegularExpressions;

namespace Hermes.Messaging;

internal sealed partial class AdapterSettings
{
    internal bool IsBridge => Platform is "signal" or "whatsapp";
    internal bool DirectEnabled { get; init; } = true;
    internal string? Account { get; init; }
    internal string? AccountUuid { get; init; }
    internal string? SessionPath { get; init; }

    private static void AddBridges(List<AdapterSettings> settings, Func<string, string?> read)
    {
        if (!string.IsNullOrWhiteSpace(read("SIGNAL_HTTP_URL")))
        {
            string? account = read("SIGNAL_ACCOUNT")?.Trim();
            if (account == null || !Phone().IsMatch(account))
                throw new InvalidOperationException("Set SIGNAL_ACCOUNT to the bot's E.164 phone number.");
            string? uuid = read("SIGNAL_ACCOUNT_UUID")?.Trim();
            if (!string.IsNullOrEmpty(uuid) && (!Guid.TryParseExact(uuid, "D", out var accountId) || accountId == Guid.Empty))
                throw new InvalidOperationException("Set SIGNAL_ACCOUNT_UUID to a Signal UUID or leave it unset.");
            settings.Add(new AdapterSettings
            {
                Platform = "signal", Token = "", Account = account, AccountUuid = uuid?.ToLowerInvariant(),
                Server = Loopback("SIGNAL_HTTP_URL"),
                Users = Ids("SIGNAL_ALLOWED_USERS", SignalIdentity),
                Channels = Ids("SIGNAL_GROUP_ALLOWED_USERS", SignalGroup, optional: true)
            });
        }

        string? enabled = read("WHATSAPP_ENABLED")?.Trim().ToLowerInvariant();
        if (enabled is null or "" or "false" or "off" or "0" or "no")
            return;
        if (enabled is not ("true" or "on" or "1" or "yes"))
            throw new InvalidOperationException("Set WHATSAPP_ENABLED to true or false.");
        if (read("WHATSAPP_MODE")?.Trim().ToLowerInvariant() is not (null or "" or "bot"))
            throw new InvalidOperationException("The local WhatsApp adapter requires a dedicated bridge in bot mode.");
        string? token = read("HERMES_WHATSAPP_BRIDGE_TOKEN")?.Trim();
        if (token is not { Length: >= 32 and <= 512 } || !ValidHeader(token))
            throw new InvalidOperationException("Set HERMES_WHATSAPP_BRIDGE_TOKEN to the existing bridge's session token.");
        string? session = read("WHATSAPP_SESSION_PATH")?.Trim();
        if (string.IsNullOrEmpty(session) || !Path.IsPathFullyQualified(session) || session.Any(char.IsControl) ||
            session.StartsWith(@"\\", StringComparison.Ordinal) || session.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("Set WHATSAPP_SESSION_PATH to the bridge's absolute local session directory.");

        string groupKey = read("WHATSAPP_GROUP_ALLOW_FROM") == null
            ? "WHATSAPP_GROUP_ALLOWED_USERS" : "WHATSAPP_GROUP_ALLOW_FROM";
        var groups = Ids(groupKey, WhatsAppGroup, optional: true);
        if (!PolicyEnabled("WHATSAPP_GROUP_POLICY", defaultEnabled: false))
            groups.Clear();
        settings.Add(new AdapterSettings
        {
            Platform = "whatsapp", Token = token, Server = Loopback("WHATSAPP_BRIDGE_URL"),
            SessionPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(session)),
            DirectEnabled = PolicyEnabled("WHATSAPP_DM_POLICY", defaultEnabled: true),
            Users = Ids("WHATSAPP_ALLOWED_USERS", WhatsAppIdentity), Channels = groups
        });

        bool PolicyEnabled(string variable, bool defaultEnabled) => read(variable)?.Trim().ToLowerInvariant() switch
        {
            null or "" => defaultEnabled,
            "allowlist" => true,
            "disabled" or "pairing" => false,
            _ => throw new InvalidOperationException($"Set {variable} to allowlist or disabled. Open access is not supported.")
        };

        HashSet<string> Ids(string variable, Func<string, string?> canonicalize, bool optional = false)
        {
            var entries = new HashSet<string>(StringComparer.Ordinal);
            foreach (string value in (read(variable) ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (canonicalize(value) is not { } id)
                    throw new InvalidOperationException($"Set {variable} to exact, comma-separated IDs. Wildcards are not allowed.");
                entries.Add(id);
            }
            if (!optional && entries.Count == 0)
                throw new InvalidOperationException($"Set {variable} to the permitted sender IDs.");
            return entries;
        }

        Uri Loopback(string variable)
        {
            // Validate the literal authority before URI normalization. Pin localhost
            // to a numeric address, so DNS and machine host aliases never participate.
            var match = BridgeAddress().Match(read(variable)?.Trim() ?? "");
            if (!match.Success || !ushort.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port))
                throw new InvalidOperationException($"Set {variable} to an HTTP loopback address with an explicit port.");
            string host = match.Groups[1].Value == "[::1]" ? "[::1]" : "127.0.0.1";
            return new Uri($"http://{host}:{port}/");
        }
    }

    [GeneratedRegex(@"^http://(127\.0\.0\.1|localhost|\[::1\]):([1-9][0-9]{0,4})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BridgeAddress();

    [GeneratedRegex(@"^\+[1-9][0-9]{1,14}\z")]
    private static partial Regex Phone();

    [GeneratedRegex(@"^\+?([1-9][0-9]{1,19})(?::[0-9]{1,5})?(?:@(s\.whatsapp\.net|lid))?\z")]
    private static partial Regex WhatsAppUser();

    [GeneratedRegex(@"^[0-9]{1,32}(?:-[0-9]{1,32})?@g\.us\z")]
    private static partial Regex GroupJid();

    internal static string? SignalIdentity(string? value) =>
        value != null && Phone().IsMatch(value) ? value :
        Guid.TryParseExact(value, "D", out Guid uuid) && uuid != Guid.Empty ? uuid.ToString("D") : null;

    internal static string? SignalGroup(string value) =>
        value.Length is >= 1 and <= 256 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_')
            ? "group:" + value : null;

    internal static string? WhatsAppGroup(string value) => GroupJid().IsMatch(value) ? value : null;

    internal static string? WhatsAppIdentity(string? value)
    {
        if (value == null)
            return null;
        var match = WhatsAppUser().Match(value);
        if (!match.Success || value.Contains(':') && !value.Contains('@'))
            return null;
        // A numeric LID and a phone number with the same digits are distinct identities.
        return match.Groups[1].Value + (match.Groups[2].Value == "lid" ? "@lid" : "@s.whatsapp.net");
    }
}
