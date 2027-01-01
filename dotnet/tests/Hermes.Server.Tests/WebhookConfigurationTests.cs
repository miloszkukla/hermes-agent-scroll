using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Server.Tests;

public sealed class WebhookConfigurationTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-hook-config-");
    private static readonly byte[] ApiHash = SHA256.HashData(Encoding.UTF8.GetBytes(ApiFixture.Key));
    private const string Valid = """{"routes":{"build":{"signature":"github","secretEnv":"BUILD_HOOK_KEY"}}}""";

    public void Dispose() => _home.Delete(true);

    private WebhookRoutes Load(string json = Valid, string? secret = WebhookFixture.Secret, string? workspace = null)
    {
        string path = Path.Combine(_home.FullName, "hooks.json");
        File.WriteAllText(path, json);
        return WebhookRoutes.Load(path, workspace, ApiHash, _ => secret);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"routes":{}}""")]
    [InlineData("""{"routes":null}""")]
    [InlineData("""{"routes":{"a":null}}""")]
    [InlineData("""{"routes":{"a":{"secretEnv":"TEST_KEY"}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic"}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"none","secretEnv":"TEST_KEY"}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secret":"embedded"}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"API_SERVER_KEY"}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"x=y"}}}""")]
    [InlineData("""{"routes":{"a/b":{"signature":"generic","secretEnv":"TEST_KEY"}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"TEST_KEY","rateLimit":0}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"TEST_KEY","maxBodyBytes":1048577}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"TEST_KEY","timeoutSeconds":301}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"TEST_KEY","events":[null]}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"TEST_KEY","signature":"linear"}}}""")]
    [InlineData("""{"routes":{"a":{"signature":"generic","secretEnv":"A"},"a":{"signature":"linear","secretEnv":"B"}}}""")]
    public void InvalidConfigurationFailsBeforeBinding(string json) =>
        Assert.Throws<ArgumentException>(() => Load(json));

    [Theory]
    [InlineData("script")]
    [InlineData("deliver")]
    [InlineData("profile")]
    [InlineData("skills")]
    [InlineData("workspace")]
    [InlineData("provider")]
    [InlineData("secret")]
    [InlineData("toolsets")]
    public void RejectsUnrecognizedOrUnsafeFields(string key)
    {
        var route = new Dictionary<string, string>
        {
            ["signature"] = "generic", ["secretEnv"] = "TEST_KEY", [key] = "untrusted-value"
        };
        var json = JsonSerializer.Serialize(new { routes = new { build = route } });
        var error = Assert.Throws<ArgumentException>(() => Load(json));
        Assert.DoesNotContain("untrusted-value", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a\nb")]
    [InlineData("INSECURE_NO_AUTH")]
    [InlineData(ApiFixture.Key)]
    public void RequiresDedicatedNonemptySecrets(string? secret) =>
        Assert.Throws<ArgumentException>(() => Load(secret: secret));

    [Theory]
    [InlineData("whsec_")]
    [InlineData("whsec_AAAA")]
    [InlineData("whsec_@@@@")]
    [InlineData("whsec_YXBpLWxvY2FsLWZpeHR1cmUta2V5")]
    public void StandardKeyMustDecodeToADedicatedNonemptyValue(string secret) =>
        Assert.Throws<ArgumentException>(() => Load(Valid.Replace("github", "standard"), secret));

    [Fact]
    public void RejectsSharedKeysEvenAcrossDifferentSchemes()
    {
        const string two = """{"routes":{"a":{"signature":"github","secretEnv":"ONE"},"b":{"signature":"linear","secretEnv":"TWO"}}}""";
        Assert.Throws<ArgumentException>(() => Load(two));
        Assert.NotNull(WebhookRoutes.Load(Path.Combine(_home.FullName, "hooks.json"), null, ApiHash, key => key + "_fixture"));
    }

    [Fact]
    public void RefusesConfigurationInsideWorkspaceOrThroughLink()
    {
        Assert.Throws<ArgumentException>(() => Load(workspace: _home.FullName));
        Assert.Throws<ArgumentException>(() => Load(new string(' ', 65537)));
        Assert.NotNull(Load());
        if (OperatingSystem.IsWindows()) return;
        var link = File.CreateSymbolicLink(Path.Combine(_home.FullName, "link.json"), Path.Combine(_home.FullName, "hooks.json"));
        Assert.Throws<ArgumentException>(() => WebhookRoutes.Load(link.FullName, null, ApiHash, _ => WebhookFixture.Secret));
    }
}
