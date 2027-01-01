using static Hermes.Messaging.Tests.BridgeFixtures;

namespace Hermes.Messaging.Tests;

public sealed class BridgeSettingsTests
{
    [Theory]
    [InlineData("http://signal.example.test:8080")]
    [InlineData("http://127.0.0.1.example.test:8080")]
    [InlineData("http://0.0.0.0:8080")]
    [InlineData("http://192.168.1.1:8080")]
    [InlineData("http://localhost@other.example.test:8080")]
    [InlineData("http://user:secret@127.0.0.1:8080")]
    [InlineData("http://localhost:8080/?token=secret")]
    [InlineData("http://127.0.0.1:8080/bridge")]
    [InlineData("http://localhost:8080/#fragment")]
    [InlineData("http://localhost")]
    [InlineData("http://localhost:0")]
    [InlineData("http://localhost:65536")]
    [InlineData("http://[::]:8080")]
    [InlineData("http://[::ffff:10.0.0.1]:8080")]
    [InlineData("http://2130706433:8080")]
    public void Local_bridges_require_an_explicit_numeric_loopback_listener(string address)
    {
        var signal = SignalEnv();
        var whatsapp = WhatsAppEnv();
        signal["SIGNAL_HTTP_URL"] = address;
        whatsapp["WHATSAPP_BRIDGE_URL"] = address;
        var error = Assert.Throws<InvalidOperationException>(() => Settings(signal));
        var other = Assert.Throws<InvalidOperationException>(() => Settings(whatsapp));
        Assert.DoesNotContain("secret", error.Message);
        Assert.DoesNotContain(BridgeSecret, other.Message);
    }

    [Fact]
    public void Hostnames_are_pinned_to_loopback_and_partial_settings_never_auto_start_a_bridge()
    {
        var env = SignalEnv();
        Assert.Equal("http://127.0.0.1:8080/", Settings(env).Server!.AbsoluteUri);
        env["SIGNAL_HTTP_URL"] = "http://[::1]:8080";
        Assert.Equal("http://[::1]:8080/", Settings(env).Server!.AbsoluteUri);
        env.Remove("SIGNAL_HTTP_URL");
        Assert.Empty(AdapterSettings.Load(env.GetValueOrDefault));

        env = WhatsAppEnv();
        env.Remove("WHATSAPP_ENABLED");
        Assert.Empty(AdapterSettings.Load(env.GetValueOrDefault));
        env["WHATSAPP_ENABLED"] = "false";
        Assert.Empty(AdapterSettings.Load(env.GetValueOrDefault));
    }

    [Theory]
    [InlineData("SIGNAL_ACCOUNT", null)]
    [InlineData("SIGNAL_ACCOUNT", "bot")]
    [InlineData("SIGNAL_ACCOUNT_UUID", "00000000-0000-0000-0000-000000000000")]
    [InlineData("SIGNAL_ALLOWED_USERS", "")]
    [InlineData("SIGNAL_ALLOWED_USERS", "*")]
    [InlineData("SIGNAL_GROUP_ALLOWED_USERS", "*")]
    [InlineData("WHATSAPP_MODE", "self-chat")]
    [InlineData("WHATSAPP_BRIDGE_URL", null)]
    [InlineData("WHATSAPP_SESSION_PATH", "relative")]
    [InlineData("WHATSAPP_ALLOWED_USERS", null)]
    [InlineData("WHATSAPP_ALLOWED_USERS", "15550000001,*")]
    [InlineData("WHATSAPP_ALLOWED_USERS", "person@example.test")]
    [InlineData("WHATSAPP_GROUP_ALLOWED_USERS", "*")]
    [InlineData("WHATSAPP_GROUP_ALLOWED_USERS", "15550000001@s.whatsapp.net")]
    [InlineData("WHATSAPP_DM_POLICY", "open")]
    [InlineData("HERMES_WHATSAPP_BRIDGE_TOKEN", "short")]
    [InlineData("HERMES_WHATSAPP_BRIDGE_TOKEN", null)]
    public void Explicit_sender_and_session_settings_are_required_even_with_a_permissive_legacy_flag(string key, string? value)
    {
        var env = key.StartsWith("SIGNAL", StringComparison.Ordinal) ? SignalEnv() : WhatsAppEnv();
        env[key] = value;
        env["SIGNAL_ALLOW_ALL_USERS"] = "true";
        env["WHATSAPP_ALLOW_ALL_USERS"] = "true";
        var error = Assert.Throws<InvalidOperationException>(() => Settings(env));
        Assert.DoesNotContain(BridgeSecret, error.ToString());
    }
}
