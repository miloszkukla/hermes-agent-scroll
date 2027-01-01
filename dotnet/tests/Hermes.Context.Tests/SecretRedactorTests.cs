namespace Hermes.Context.Tests;

public class SecretRedactorTests
{
    [Theory]
    [InlineData("API_KEY=opaqueTestValue")]
    [InlineData("export PROVIDER_TOKEN='opaqueTestValue'")]
    [InlineData("spring.datasource.password: opaqueTestValue")]
    [InlineData("{\"apiKey\": \"opaqueTestValue\"}")]
    [InlineData("{\"client_secret\":\"a\\\"wrapped opaqueTestValue\"}")]
    [InlineData("KEY='a sentence with opaqueTestValue inside'")]
    [InlineData("https://name:opaqueTestValue@host/path")]
    [InlineData("https://host/callback?auth=opaqueTestValue&x=3")]
    [InlineData("/path?q=public#api%255fkey=opaqueTestValue;keep=yes")]
    [InlineData("url?X-Amz-Signature=opaqueTestValue")]
    [InlineData("jdbc:mysql://db/app?user=test&PWD=opaqueTestValue")]
    [InlineData("postgresql://db/app?sslpassword=opaqueTestValue")]
    [InlineData("https://hooks.slack.com/services/example/app/opaqueTestValue")]
    [InlineData("https://discord.com/api/webhooks/1234567890/opaqueTestValue")]
    [InlineData("https://tenant.webhook.office.com/webhookb2/sample@sample/IncomingWebhook/opaqueTestValue/id")]
    [InlineData("aUtHoRiZaTiOn: Basic opaqueTestValue")]
    [InlineData("Bearer opaqueTestValue")]
    [InlineData("x-api-key: opaqueTestValue")]
    [InlineData("Cookie: session=opaqueTestValue; path=/")]
    [InlineData("cli --password 'a phrase opaqueTestValue' --next")]
    [InlineData("sk-opaqueTestValue")]
    [InlineData("github_pat_opaqueTestValue")]
    [InlineData("ctx7sk-opaqueTestValue")]
    [InlineData("xoxb-opaqueTestValue")]
    [InlineData("bot0123456789:opaqueTestValue000000000000000000")]
    [InlineData("eyJopaqueTestValue.payload.signature")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nopaqueTestValue\n-----END RSA PRIVATE KEY-----")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nopaqueTestValue")]
    public void RedactsCredentialShapes(string input)
    {
        var masked = SecretRedactor.Redact(input);
        Assert.DoesNotContain("opaqueTestValue", masked);
        Assert.Equal(masked, SecretRedactor.Redact(masked));
    }

    [Fact]
    public void HandlesSplitTokensAndPreservesOrdinaryLineBreaks()
    {
        var input = "intro\nsk-frag\u200bmentWords\ntrailer words";
        var masked = SecretRedactor.Redact(input);
        Assert.DoesNotContain("frag", masked);
        Assert.DoesNotContain("mentWords", masked);
        Assert.Contains("intro", masked);
        Assert.Contains("trailer", masked);
        Assert.Equal("unrelated\ncontent", SecretRedactor.Redact("unrelated\ncontent"));
    }

    [Theory]
    [InlineData("\u001b[32m", "\u001b[0m")]
    [InlineData("\u001b[38;5;200m", "\u001b[?25h")]
    [InlineData("\u009b31m", "\u009b0m")]
    [InlineData("\u001b(B", "\u001b[m")]
    public void TerminalColoursDoNotHideCredentialsOrConsumeSurroundingText(string start, string end)
    {
        var coloured = $"{start}sk-opaqueTestValue{end}\nordinary text";
        Assert.Equal($"{start}***{end}\nordinary text", SecretRedactor.Redact(coloured));
        var split = $"first sk-opaqueTest{start}Value{end} and another sk-opaqueTest{start}Value{end}";
        Assert.Equal($"first ***{end} and another ***{end}", SecretRedactor.Redact(split));
        Assert.Equal($"{start}ordinary text{end}", SecretRedactor.Redact($"{start}ordinary text{end}"));
    }

    [Fact]
    public void ExactValuesAndReferencesAreHandledSeparately()
    {
        var text = "API_KEY=os.getenv('MY_KEY')\nprivate-value\nMAX_TOKENS=2000\nsession_id=1234\nsecretary=person";
        var redacted = SecretRedactor.Redact(text, ["private-value", "value"]);
        Assert.Contains("os.getenv", redacted);
        Assert.Contains("MAX_TOKENS=2000", redacted);
        Assert.Contains("session_id=1234", redacted);
        Assert.Contains("secretary=person", redacted);
        Assert.DoesNotContain("private", redacted);
    }

    [Fact]
    public void LargePlainResultsKeepTheirContentAndMaskCredentialsAtTheTail()
    {
        var plain = new string('a', 500_000);
        var prefix = "{\"content\":\"" + plain + "\",\"next\":";
        const string tail = "\"sk-0123456789abcdefghij\"}\nAUTHORIZATION: Bearer opaqueTestValue\npassword='another value'";
        Assert.Equal(prefix + "\"***\"}\nAUTHORIZATION: ***\npassword='***'", SecretRedactor.Redact(prefix + tail));
    }

    [Fact]
    public void SourceModePreservesAssignmentsButMasksKnownCredentialFormats()
    {
        Assert.Equal("key = Get();", SecretRedactor.RedactCode("key = Get();"));
        Assert.Equal("CancellationToken token = default;", SecretRedactor.RedactCode("CancellationToken token = default;"));
        Assert.Equal("api_key = \"***\"", SecretRedactor.RedactCode("api_key = \"sensitive-example\""));
        Assert.Equal("password = '***'", SecretRedactor.RedactCode("password = 'example'"));
        Assert.Equal("api_key = os.getenv('MY_KEY')", SecretRedactor.RedactCode("api_key = os.getenv('MY_KEY')"));
        Assert.Equal("token = \"\"", SecretRedactor.RedactCode("token = \"\""));
        Assert.DoesNotContain("abcdefghijklmnop", SecretRedactor.RedactCode("var value = \"sk-abcdefghijklmnop\";"));
    }
}
