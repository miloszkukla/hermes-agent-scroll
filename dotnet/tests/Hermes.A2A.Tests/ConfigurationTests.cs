namespace Hermes.A2A.Tests;

public sealed class ConfigurationTests
{
    [Theory]
    [InlineData("""{"peers":[{"name":"a","url":"http://peer.invalid"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid/other/../peer"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://user:pass@peer.invalid"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid/?token=value"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","rpcUrl":"https://other.invalid"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","rpcUrl":"https://peer.invalid:8443"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","timeoutSeconds":301}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","tenant":"other/tenant"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","tokenVariable":"API_SERVER_KEY"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","tokenVariable":"HERMES_REMOTE_SESSION_TOKEN"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","token":"inline-secret"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid"},{"name":"A","url":"https://peer.invalid"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://a.invalid","tokenVariable":"KEY"},{"name":"b","url":"https://b.invalid","tokenVariable":"KEY"}]}""")]
    [InlineData("""{"peers":[{"name":"a","url":"https://peer.invalid","capabilities":null}]}""")]
    [InlineData("""{"peers":[null]}""")]
    [InlineData("""{"peers":[],"peers":[]}""")]
    public void UnsafeOrAmbiguousPeerSettingsAreRejectedWithoutEchoingTheInput(string json)
    {
        var error = Assert.Throws<ArgumentException>(() => A2aTools.Validate(json));
        Assert.DoesNotContain("inline-secret", error.ToString());
        Assert.DoesNotContain("user:pass", error.ToString());
    }

    [Fact]
    public void ValidationAcceptsAnOperatorPinnedRpcPathWithoutConsultingTheEnvironment()
    {
        var peer = Assert.Single(A2aTools.Validate("""
            {"peers":[{"name":"a","url":"https://peer.invalid","rpcUrl":"https://peer.invalid/rpc",
                       "tokenVariable":"NOT_SET","capabilities":["research"]}]}
            """));
        Assert.Equal("https://peer.invalid/rpc", peer.RpcUrl);
        Assert.Equal(120, peer.TimeoutSeconds);
        Assert.Equal(["research"], peer.Capabilities);
    }
}
