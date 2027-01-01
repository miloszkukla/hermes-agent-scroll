using MailKit.Security;

namespace Hermes.Messaging.Tests;

public sealed partial class EmailTests : IDisposable
{
    internal const string Secret = "synthetic-password";
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-message-email-");
    private readonly HttpClient _client = new(new FixtureHttp());
    private string Database => Path.Combine(_home.FullName, "messaging.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> EnvironmentForMail() => new()
    {
        ["EMAIL_ENABLED"] = "true",
        ["EMAIL_ADDRESS"] = "hermes@bot.test",
        ["EMAIL_PASSWORD"] = Secret,
        ["EMAIL_IMAP_HOST"] = "imap.bot.test",
        ["EMAIL_SMTP_HOST"] = "smtp.bot.test",
        ["EMAIL_AUTHSERV_ID"] = "mx.trusted.test",
        ["EMAIL_ALLOWED_USERS"] = "owner@example.com,friend@example.com"
    };

    private static AdapterSettings Settings(Dictionary<string, string?>? env = null) =>
        Assert.Single(AdapterSettings.Load((env ?? EnvironmentForMail()).GetValueOrDefault));

    [Fact]
    public void Email_is_opt_in_and_requires_verified_transport_for_both_services()
    {
        var env = EnvironmentForMail();
        env.Remove("EMAIL_ENABLED");
        Assert.Empty(AdapterSettings.Load(env.GetValueOrDefault));
        env["EMAIL_ENABLED"] = "true";
        var options = Settings(env).Email!;
        Assert.Equal(993, options.ImapPort);
        Assert.Equal(SecureSocketOptions.SslOnConnect, options.ImapSecurity);
        Assert.Equal(587, options.SmtpPort);
        Assert.Equal(SecureSocketOptions.StartTls, options.SmtpSecurity);
        env["EMAIL_PASSWORD"] = "rotated";
        Assert.Equal(options.Identity, Settings(env).Email!.Identity);
        env["EMAIL_SMTP_PORT"] = "465";
        var updated = Settings(env).Email!;
        Assert.Equal(SecureSocketOptions.SslOnConnect, updated.SmtpSecurity);
        Assert.NotEqual(options.Identity, updated.Identity);
    }

    [Theory]
    [InlineData("EMAIL_ENABLED", "maybe")]
    [InlineData("EMAIL_ADDRESS", "some name <owner@example.com>")]
    [InlineData("EMAIL_IMAP_HOST", "http://host.test")]
    [InlineData("EMAIL_IMAP_HOST", "bad@host.test")]
    [InlineData("EMAIL_SMTP_HOST", null)]
    [InlineData("EMAIL_IMAP_PORT", "-1")]
    [InlineData("EMAIL_SMTP_PORT", "65536")]
    [InlineData("EMAIL_PASSWORD", null)]
    [InlineData("EMAIL_AUTHSERV_ID", null)]
    [InlineData("EMAIL_AUTHSERV_ID", "*")]
    [InlineData("EMAIL_ALLOWED_USERS", null)]
    [InlineData("EMAIL_ALLOWED_USERS", "*@example.com")]
    [InlineData("EMAIL_ALLOWED_USERS", "K@example.com")]
    [InlineData("EMAIL_ALLOWED_USERS", "owner@example.com,Hermes@bot.test")]
    [InlineData("EMAIL_IMAP_SECURITY", "none")]
    [InlineData("EMAIL_SMTP_SECURITY", "auto")]
    [InlineData("EMAIL_IMAP_TLS_VERIFY", "0")]
    [InlineData("EMAIL_SMTP_TLS_VERIFY", "no")]
    [InlineData("EMAIL_TRUST_FROM_HEADER", "true")]
    [InlineData("EMAIL_ALLOW_ALL_USERS", "1")]
    [InlineData("EMAIL_POLL_INTERVAL", "0")]
    public void Unsafe_or_incomplete_settings_are_rejected_without_printing_credentials(string name, string? value)
    {
        var env = EnvironmentForMail();
        env[name] = value;
        var error = Assert.Throws<InvalidOperationException>(() => Settings(env));
        Assert.DoesNotContain(Secret, error.ToString());
    }

    [Theory]
    [InlineData(Letter.Pass)]
    [InlineData("MX.TRUSTED.TEST; DMARC=pass header.from=EXAMPLE.COM")]
    [InlineData("mx.trusted.test;\r\n dkim=pass (good signature) header.d=example.com")]
    [InlineData("mx.trusted.test; spf=pass smtp.mailfrom=owner@example.com")]
    public void Pinned_receiving_service_must_verify_the_allowed_senders_domain(string assessment)
    {
        var letter = Letter.Create(sender: "OWNER@example.com", auth: assessment);
        var settings = Settings();
        var header = Assert.IsType<EmailMessage.Metadata>(EmailMessage.Preflight(letter.Headers, settings));
        Assert.Equal("owner@example.com", header.Sender);
        Assert.Equal("one@example.com", header.MessageId);
        Assert.Equal("[Subject: Agenda]\n\nhello", EmailMessage.Body(letter.Body, header, settings));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mx.trusted.test; none")]
    [InlineData("mx.trusted.test.invalid; dmarc=pass header.from=example.com")]
    [InlineData("foreign.test; none\r\nAuthentication-Results: " + Letter.Pass)]
    [InlineData("mx.trusted.test; dmarc=fail header.from=example.com\r\nAuthentication-Results: " + Letter.Pass)]
    [InlineData("mx.trusted.test; dmarc=fail header.from=example.com; dkim=pass header.d=example.com")]
    [InlineData("mx.trusted.test; dmarc=pass header.from=example.com header.from=foreign.test")]
    [InlineData("mx.trusted.test; dmarc=pass header.from=example.com.invalid")]
    [InlineData("mx.trusted.test; dmarc=pass (header.from=example.com)")]
    [InlineData("mx.trusted.test; dkim=pass header.d=unrelated.test")]
    [InlineData("mx.trusted.test; spf=pass smtp.mailfrom=other@example.com")]
    [InlineData("mx.trusted.test; spf=fail reason=\"dmarc=pass header.from=example.com\"")]
    public void An_untrusted_or_unaligned_authentication_result_cannot_authorize_email(string? assessment)
    {
        Assert.Null(EmailMessage.Preflight(Letter.Create(auth: assessment).Headers, Settings()));
    }

    [Theory]
    [InlineData("From: friend@example.com")]
    [InlineData("To: other@example.com")]
    [InlineData("Sender: friend@example.com")]
    [InlineData("Reply-To: friend@example.com")]
    [InlineData("Cc: friend@example.com")]
    [InlineData("Bcc: friend@example.com")]
    [InlineData("Resent-From: owner@example.com")]
    [InlineData("Message-ID: <another@example.com>")]
    [InlineData("In-Reply-To: <one@example.com>")]
    [InlineData("In-Reply-To: <a@example.com> <b@example.com>")]
    [InlineData("References: ambiguous")]
    [InlineData("Auto-Submitted: auto-replied")]
    [InlineData("Auto-Submitted: auto-generated")]
    [InlineData("X-Hermes-Auto-Reply: yes")]
    [InlineData("X-Auto-Response-Suppress: All")]
    [InlineData("Precedence: bulk")]
    [InlineData("Return-Path: <>")]
    [InlineData("List-Id: Newsletter")]
    [InlineData("List-Unsubscribe: <mailto:team@example.com>")]
    public void Ambiguous_or_automated_mail_is_blocked_by_headers_only(string extra)
    {
        Assert.Null(EmailMessage.Preflight(Letter.Create(extra: extra).Headers, Settings()));
    }

    [Fact]
    public void Sender_identity_never_expands_a_single_allowlist_entry_to_another_mailbox()
    {
        var env = EnvironmentForMail();
        env["EMAIL_ALLOWED_USERS"] += ",kevin@example.com";
        var settings = Settings(env);
        foreach (var sender in new[] { "owner@example.com,friend@example.com", "owner@example.com;friend@example.com",
            "owner@example.com@example.com", "owner:friend@example.com", "owner\"@example.com", "@example.com", "Kevin@example.com" })
            Assert.Null(EmailMessage.Preflight(Letter.Create(sender: sender).Headers, settings));
        Assert.Equal("kevin@example.com", EmailMessage.Preflight(Letter.Create(sender: "Kevin@EXAMPLE.COM").Headers, settings)?.Sender);
    }

    [Fact]
    public void Bounded_multipart_intake_skips_attachments_html_and_nested_messages()
    {
        var settings = Settings();
        string? Read(Letter letter)
        {
            var header = EmailMessage.Preflight(letter.Headers, settings);
            return header == null ? null : EmailMessage.Body(letter.Body, header, settings);
        }

        Assert.Null(Read(Letter.Create(type: "text/html")));
        Assert.Null(Read(Letter.Create(type: "message/rfc822")));
        Assert.Null(Read(Letter.Create(type: "multipart/report; boundary=part",
            text: "--part\r\nContent-Type: text/plain\r\n\r\ndelivery failure\r\n--part--\r\n")));
        Assert.Null(Read(Letter.Create(text: "  \r\n ")));
        Assert.Null(Read(Letter.Create(subject: new string('s', 257))));
        Assert.Null(Read(Letter.Create(text: new string('x', 50_001))));
        Assert.Null(Read(Letter.Create() with { Body = new byte[1_048_577] }));
        Assert.Null(Read(Letter.Create() with { Headers = new byte[65_537] }));
        Assert.Null(Read(Letter.Create(extra: "Content-Disposition: attachment; filename=hidden.txt")));
        Assert.Equal("!help", Read(Letter.Create(text: "!help")));
        Assert.Equal("verified text", Read(Letter.Create(subject: "Re: Agenda", type: "multipart/mixed; boundary=part",
            text: "--part\r\nContent-Type: text/plain\r\nContent-Disposition: attachment\r\n\r\nhidden text\r\n" +
                  "--part\r\nContent-Type: text/html\r\n\r\nprivate\r\n" +
                  "--part\r\nContent-Type: text/plain\r\n\r\nverified text\r\n--part--\r\n")));
    }

    public void Dispose()
    {
        _client.Dispose();
        _home.Delete(true);
    }
}
