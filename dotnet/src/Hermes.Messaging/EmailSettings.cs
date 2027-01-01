using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MailKit.Security;

namespace Hermes.Messaging;

internal sealed class EmailSettings
{
    internal required string Address { get; init; }
    internal required string AuthService { get; init; }
    internal required string ImapHost { get; init; }
    internal required int ImapPort { get; init; }
    internal required SecureSocketOptions ImapSecurity { get; init; }
    internal required string SmtpHost { get; init; }
    internal required int SmtpPort { get; init; }
    internal required SecureSocketOptions SmtpSecurity { get; init; }
    internal required TimeSpan PollInterval { get; init; }

    internal string Identity => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { Address, AuthService, ImapHost, ImapPort, ImapSecurity, SmtpHost, SmtpPort, SmtpSecurity })));

    internal static bool Domain(string domain) => domain.Length is >= 1 and <= 253 &&
        domain.Split('.').All(label => label.Length is >= 1 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) && Uri.CheckHostName(domain) == UriHostNameType.Dns;

    internal static string? Mailbox(string address)
    {
        if (address.Length > 254 || address.Split('@') is not [var local, var domain] || !Domain(domain) ||
            local.Length is < 1 or > 64 || local.StartsWith('.') || local.EndsWith('.') || local.Contains("..") ||
            !local.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+'))
            return null;
        // Never case-fold a non-ASCII lookalike onto an allowed address.
        return address.ToLowerInvariant();
    }
}

internal sealed partial class AdapterSettings
{
    internal EmailSettings? Email { get; init; }

    private static void AddEmail(List<AdapterSettings> settings, Func<string, string?> read)
    {
        string? enabled = read("EMAIL_ENABLED")?.Trim().ToLowerInvariant();
        if (enabled is null or "" or "false" or "off" or "no" or "0")
            return;
        if (enabled is not ("true" or "on" or "yes" or "1"))
            throw new InvalidOperationException("Set EMAIL_ENABLED to true or false.");
        foreach (var key in new[] { "EMAIL_TRUST_FROM_HEADER", "EMAIL_ALLOW_ALL_USERS" })
            if (read(key)?.Trim().ToLowerInvariant() is not (null or "" or "0" or "off" or "false" or "no"))
                throw new InvalidOperationException("Email requires an explicit allowlist and authenticated sender domains.");
        foreach (var key in new[] { "EMAIL_IMAP_TLS_VERIFY", "EMAIL_SMTP_TLS_VERIFY" })
            if (read(key)?.Trim().ToLowerInvariant() is not (null or "" or "1" or "on" or "true" or "yes"))
                throw new InvalidOperationException("Email requires TLS certificate verification.");

        string account = EmailSettings.Mailbox(read("EMAIL_ADDRESS")?.Trim() ?? "") ??
            throw new InvalidOperationException("Set EMAIL_ADDRESS to the dedicated mailbox address.");
        string? password = read("EMAIL_PASSWORD");
        if (string.IsNullOrWhiteSpace(password) || password.Length > 8192 || password.Any(char.IsControl))
            throw new InvalidOperationException("Set EMAIL_PASSWORD to the mailbox credential.");
        var users = new HashSet<string>(StringComparer.Ordinal);
        foreach (string value in (read("EMAIL_ALLOWED_USERS") ?? "").Split(',', StringSplitOptions.TrimEntries))
        {
            if (EmailSettings.Mailbox(value) is not { } address || address == account)
                throw new InvalidOperationException("Set EMAIL_ALLOWED_USERS to full recipient addresses, excluding the bot itself.");
            users.Add(address);
        }

        int smtpPort = Number("EMAIL_SMTP_PORT", 587);
        var options = new EmailSettings
        {
            Address = account, AuthService = Host("EMAIL_AUTHSERV_ID"),
            ImapHost = Host("EMAIL_IMAP_HOST"), ImapPort = Number("EMAIL_IMAP_PORT", 993),
            ImapSecurity = Security("EMAIL_IMAP_SECURITY", true),
            SmtpHost = Host("EMAIL_SMTP_HOST"), SmtpPort = smtpPort,
            SmtpSecurity = Security("EMAIL_SMTP_SECURITY", smtpPort == 465),
            PollInterval = TimeSpan.FromSeconds(Number("EMAIL_POLL_INTERVAL", 15, 5, 3600))
        };
        settings.Add(new AdapterSettings { Platform = "email", Email = options, Users = users, Channels = [], Token = password });

        string Host(string key)
        {
            string value = read(key)?.Trim() ?? "";
            return EmailSettings.Domain(value) ? value.ToLowerInvariant() :
                throw new InvalidOperationException($"Set {key} to an exact DNS hostname.");
        }

        int Number(string key, int fallback, int minimum = 1, int maximum = 65535)
        {
            string? value = read(key)?.Trim();
            if (string.IsNullOrEmpty(value)) return fallback;
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                number >= minimum && number <= maximum ? number :
                throw new InvalidOperationException($"Set {key} between {minimum} and {maximum}.");
        }

        SecureSocketOptions Security(string key, bool implicitTls) => read(key)?.Trim().ToLowerInvariant() switch
        {
            null or "" => implicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            "tls" or "ssl" or "implicit" => SecureSocketOptions.SslOnConnect,
            "starttls" => SecureSocketOptions.StartTls,
            _ => throw new InvalidOperationException($"Set {key} to tls or starttls.")
        };
    }
}
