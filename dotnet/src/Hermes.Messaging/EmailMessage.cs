using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Cryptography;

namespace Hermes.Messaging;

/// <summary>Bounded, single-recipient email intake. All routing comes from the original authenticated envelope.</summary>
internal static partial class EmailMessage
{
    internal const int MaxHeaderBytes = 64 * 1024;
    internal const int MaxMessageBytes = 1024 * 1024;
    internal const int MaxText = 50_000;
    internal sealed record Metadata(string Sender, string Subject, string MessageId, string References)
    {
        public override string ToString() => "Email envelope";
    }

    private static readonly string[] Automated =
    [
        "noreply", "no-reply", "no_reply", "donotreply", "do-not-reply", "mailer-daemon", "postmaster",
        "bounce", "notifications@", "automated@", "auto-confirm", "auto-reply", "automailer"
    ];

    private static readonly ParserOptions Parser = new()
    {
        AddressParserComplianceMode = RfcComplianceMode.Strict,
        AllowUnquotedCommasInAddresses = false,
        MaxAddressGroupDepth = 2,
        MaxMimeDepth = 8,
        MaxHeaderLength = MaxHeaderBytes
    };

    [GeneratedRegex(@"^[A-Za-z0-9._+%=-]{1,150}@[A-Za-z0-9.-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    internal static bool ValidId(string? id) => id != null && Identifier().IsMatch(id);

    private static string? ReadId(string id) =>
        id.StartsWith('<') && id.EndsWith('>') && id.Length > 2 && ValidId(id[1..^1]) ? id[1..^1] : null;

    internal static bool ValidSubject(string? value) =>
        value is { Length: > 0 and <= 256 } && !value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    private static string? Address(Header? header)
    {
        if (header == null || header.RawValue.Length > 2048 ||
            !InternetAddressList.TryParse(Parser, header.RawValue, out var addresses) ||
            addresses.Count != 1 || addresses[0] is not MailboxAddress address || address.Route.Count != 0)
            return null;
        return EmailSettings.Mailbox(address.Address);
    }

    private static bool Authenticated(Header? first, string sender, string expectedService)
    {
        if (first == null || first.RawValue.Length > 16_384 || first.RawValue.Any(b => b > 127) ||
            !AuthenticationResults.TryParse(first.RawValue, out var verdict) ||
            !string.Equals(verdict.AuthenticationServiceIdentifier, expectedService, StringComparison.OrdinalIgnoreCase))
            return false;

        // Only the receiving service's first Authentication-Results is trusted.
        // Parse properties within the method that asserted them, never by
        // searching for substrings in comments or quoted display text.
        string domain = sender[(sender.IndexOf('@') + 1)..];
        static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static bool Pass(AuthenticationMethodResult result) => Equal(result.Result, "pass");
        static string? Property(AuthenticationMethodResult result, string kind, string name)
        {
            var values = result.Properties.Where(p => Equal(p.PropertyType, kind) && Equal(p.Property, name)).ToArray();
            return values.Length == 1 ? values[0].Value : null;
        }
        var dmarc = verdict.Results.Where(r => Equal(r.Method, "dmarc")).ToArray();
        if (dmarc.Length != 0)
            return dmarc.Length == 1 && Pass(dmarc[0]) &&
                Property(dmarc[0], "header", "from") is { } from && Equal(from, domain);
        if (verdict.Results.Any(r => Equal(r.Method, "dkim") && Pass(r) &&
            Property(r, "header", "d") is { } signed && Equal(signed, domain)))
            return true;
        var spf = verdict.Results.Where(r => Equal(r.Method, "spf")).ToArray();
        return spf.Length == 1 && Pass(spf[0]) && Property(spf[0], "smtp", "mailfrom") is { } envelope && Equal(envelope, sender);
    }

    private static Metadata? Verify(HeaderList headers, AdapterSettings settings)
    {
        var mail = settings.Email!;
        if (headers.Count > 256)
            return null;
        var fields = headers.ToLookup(h => h.Field, StringComparer.OrdinalIgnoreCase);
        foreach (string field in new[] { "From", "To", "Sender", "Subject", "Reply-To", "Message-ID", "In-Reply-To", "References" })
            if (fields[field].Skip(1).Any())
                return null;
        string? sender = Address(fields["From"].FirstOrDefault());
        if (sender == null || sender == mail.Address || !settings.Users.Contains(sender) ||
            Address(fields["To"].FirstOrDefault()) != mail.Address ||
            fields["Sender"].Any(h => Address(h) != sender) || fields["Reply-To"].Any(h => Address(h) != sender) ||
            Automated.Any(value => sender.Contains(value, StringComparison.Ordinal)) ||
            headers.Any(h => h.Field.ToLowerInvariant() switch
            {
                "auto-submitted" => !h.Value.Trim().Equals("no", StringComparison.OrdinalIgnoreCase),
                "precedence" => h.Value.Trim().ToLowerInvariant() is "bulk" or "list" or "junk",
                "return-path" => h.Value.Trim() == "<>",
                "x-auto-response-suppress" or "list-unsubscribe" or "list-id" or "x-hermes-auto-reply" or
                    "resent-from" or "resent-to" or "cc" or "bcc" => true,
                _ => false
            }) ||
            !Authenticated(fields["Authentication-Results"].FirstOrDefault(), sender, mail.AuthService))
            return null;

        string? messageId = ReadId(headers["Message-ID"]?.Trim() ?? "");
        string subject = headers["Subject"]?.Trim() ?? "";
        if (subject.Length == 0) subject = "Hermes";
        if (messageId == null || !ValidSubject(subject))
            return null;
        var references = new List<string>();
        foreach (string field in new[] { "References", "In-Reply-To" })
        {
            if (headers[field] is not { } raw) continue;
            if (raw.Length > 4096) return null;
            var ids = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (ids.Length is 0 or > 32 || field == "In-Reply-To" && ids.Length != 1)
                return null;
            foreach (string value in ids)
            {
                if (ReadId(value) is not { } reference || reference == messageId)
                    return null;
                if (!references.Contains(reference))
                    references.Add(reference);
            }
        }
        return new(sender, subject, messageId, string.Join(' ', references));
    }

    internal static Metadata? Preflight(byte[]? headers, AdapterSettings settings)
    {
        if (headers is not { Length: > 0 and <= MaxHeaderBytes })
            return null;
        try
        {
            using var stream = new MemoryStream(headers, writable: false);
            return Verify(HeaderList.Load(Parser, stream), settings);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    internal static string? Body(byte[]? raw, Metadata expected, AdapterSettings settings)
    {
        if (raw is not { Length: > 0 and <= MaxMessageBytes })
            return null;
        try
        {
            using var stream = new MemoryStream(raw, writable: false);
            using var message = MimeMessage.Load(Parser, stream);
            if (Verify(message.Headers, settings) != expected || message.Body == null ||
                Plain(message.Body) is not { } body || body.Length > MaxText || body.Contains('\0'))
                return null;
            body = body.Trim();
            if (body.Length == 0) return null;
            if (!body.StartsWith('/') && !body.StartsWith('!') &&
                !expected.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase))
                body = "[Subject: " + expected.Subject + "]\n\n" + body;
            return body.Length <= MaxText ? body : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    private static string? Plain(MimeEntity entity)
    {
        if (entity.IsAttachment) return null;
        if (entity is TextPart { IsPlain: true, FileName: null } text)
            return text.Text;
        if (entity is Multipart parts && parts.ContentType.MediaSubtype.ToLowerInvariant() is "mixed" or "alternative" or "related")
            foreach (var child in parts)
                if (Plain(child) is { } result) return result;
        return null;
    }

    internal static MimeMessage Reply(EmailSettings settings, IncomingMessage input, string text)
    {
        if (!ValidId(input.EventId) || !ValidId(input.ThreadId) || !ValidSubject(input.EmailSubject) ||
            EmailSettings.Mailbox(input.SenderId) != input.SenderId || input.SenderId != input.ChatId)
            throw new ConfigurationFailure();
        string subject = input.EmailSubject!;
        if (text.Length > MaxText)
        {
            const string ending = "\n\n[Reply shortened]";
            int end = MaxText - ending.Length;
            if (char.IsHighSurrogate(text[end - 1])) end--;
            text = text[..end] + ending;
        }
        var reply = new MimeMessage
        {
            MessageId = $"hermes-{Guid.NewGuid():N}@{settings.Address.Split('@')[1]}",
            InReplyTo = input.EventId,
            Subject = subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? subject : "Re: " + subject,
            Body = new TextPart("plain") { Text = text }
        };
        reply.From.Add(new MailboxAddress("", settings.Address));
        reply.To.Add(new MailboxAddress("", input.SenderId));
        if (input.ThreadId != input.EventId) reply.References.Add(input.ThreadId!);
        reply.References.Add(input.EventId);
        reply.Headers.Add("Auto-Submitted", "auto-replied");
        reply.Headers.Add("X-Auto-Response-Suppress", "All");
        reply.Headers.Add("X-Hermes-Auto-Reply", "yes");
        return reply;
    }
}
