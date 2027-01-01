namespace Hermes.Runtime.Tests;

public sealed class FastModeRouteTests
{
    [Theory]
    [InlineData(ProviderKind.ChatCompletions, "https://api.openai.com", "gpt-5.4", true, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1/", "gpt-6-astra", true, true)]
    [InlineData(ProviderKind.ChatCompletions, "https://API.OPENAI.COM:443/v1/chat/completions", "openai/gpt-6-astra-900k", true, true)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1/responses/", "gpt-6.1-sol:variant", true, true)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "gpt-6.1-sol-mini", true, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "gpt-6.1-sol-codex", false, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "openai/GPT-5-CODEX:tag", false, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "o1-preview", true, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "o3", true, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "o4-mini", true, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "o2", false, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "", false, false)]
    [InlineData(ProviderKind.Responses, "https://us.api.openai.com/", "gpt-6.2-astra", true, true)]
    [InlineData(ProviderKind.Responses, "https://us.api.openai.com/v1", "gpt-6.2-sol", true, true)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "gpt-6.2-astra", true, false)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "gpt-6.2-sol", true, false)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "openai/gpt-6.1-sol-900k", true, true)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "gpt-6.1-terra", true, false)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "gpt-6-luna", true, false)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "gpt-6-astra", false, false)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "gpt-6-sol", false, false)]
    [InlineData(ProviderKind.Responses, "https://eu.api.openai.com/v1", "gpt-5.4", false, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1/messages", "claude-opus-4-8-20260601", true, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com", "anthropic/claude-opus-5.5:variant", true, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1", "claude-opus-5", true, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1", "claude-fable-5-2", true, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1", "claude-mythos-5.2", true, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1", "claude-opus-5-5-fast", false, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1", "claude-opus-4.7", false, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1", "claude-opus-4-6", false, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1", "claude.opus.5", false, false)]
    [InlineData(ProviderKind.ChatCompletions, "https://api.x.ai/v1", "grok-4.6", true, false)]
    [InlineData(ProviderKind.Responses, "https://api.x.ai/v1/responses", "xai/grok_4.6_preview", true, false)]
    [InlineData(ProviderKind.Responses, "https://api.x.ai/v1", "grok-4.60", false, false)]
    [InlineData(ProviderKind.Responses, "https://api.x.ai/v1", "grok-4.5", false, false)]
    [InlineData(ProviderKind.ChatCompletions, "https://api.anthropic.com/v1", "claude-opus-5", false, false)]
    [InlineData(ProviderKind.Anthropic, "https://api.openai.com/v1", "gpt-6.2-sol", false, false)]
    [InlineData(ProviderKind.Responses, "https://api.openai.com/v1", "grok-4.6", false, false)]
    [InlineData(ProviderKind.Responses, "https://api.x.ai/v1", "gpt-5.4", false, false)]
    public void FirstPartyMatrixMatchesPinnedModelAndRegionalRules(ProviderKind kind, string url,
        string model, bool fast, bool ultrafast)
    {
        var route = new ProviderOptions(kind, url, model);
        Assert.True(FastModeWindow.Supports(route, FastMode.Normal));
        Assert.Equal(fast, FastModeWindow.Supports(route, FastMode.Fast));
        Assert.Equal(fast, FastModeWindow.Supports(route, FastMode.Auto));
        Assert.Equal(fast, FastModeWindow.Supports(route, FastMode.Cold));
        Assert.Equal(ultrafast, FastModeWindow.Supports(route, FastMode.Ultrafast));
    }

    [Theory]
    [InlineData("http://api.openai.com/v1")]
    [InlineData("https://api.openai.com:8443/v1")]
    [InlineData("https://api.openai.com./v1")]
    [InlineData("https://api.openai.com.proxy.invalid/v1")]
    [InlineData("https://api.openai.com@proxy.invalid/v1")]
    [InlineData("https://other@api.openai.com/v1")]
    [InlineData("https://@api.openai.com/v1")]
    [InlineData("https://api.openai.com/v1?")]
    [InlineData("https://api.openai.com/v1?auth=fixture")]
    [InlineData("https://api.openai.com/v1#")]
    [InlineData("https://api.openai.com/v1#x")]
    [InlineData("https://api.openai.com/tenant/v1")]
    [InlineData("https://api.openai.com/other/../v1")]
    [InlineData("https://api.openai.com/other/%2e%2e/v1")]
    [InlineData("https://api.openai.com/v%31")]
    [InlineData("https://api.openai.com/V1")]
    [InlineData("https://api.openai.com/v1//")]
    [InlineData("https://api.openai.com\\v1")]
    [InlineData("https://api.openai.com/v1/messages")]
    [InlineData("https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.openai.com/responses")]
    [InlineData("https://api.openai.com/v1/responses/other")]
    [InlineData("https://api.openai.com/v1\n")]
    [InlineData("https://ca.api.openai.com/v1")]
    [InlineData("https://chatgpt.com/backend-api/codex")]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("https://inference-api.nousresearch.com/v1")]
    [InlineData("https://bedrock-runtime.us-east-1.amazonaws.com/v1")]
    [InlineData("https://tenant.openai.azure.com/v1")]
    [InlineData("http://127.0.0.1/v1")]
    [InlineData("https://localhost/v1")]
    [InlineData("")]
    public void UnsupportedRoutesRejectAllAcceleratedModesBeforeDispatch(string url)
    {
        using var fixture = new ProviderFixture();
        using var client = new HttpClient(fixture, disposeHandler: false);
        foreach (var mode in new[] { FastMode.Fast, FastMode.Auto, FastMode.Cold, FastMode.Ultrafast })
        {
            var route = new ProviderOptions(ProviderKind.Responses, url, "gpt-6.2-astra") { FastWindow = new(mode, true) };
            Assert.False(FastModeWindow.Supports(route, mode));
            Assert.Throws<ArgumentException>(() => new HttpChatProvider(client, route));
        }
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public void UnknownModeIsNeverAnAliasForAPaidTier()
    {
        var route = new ProviderOptions(ProviderKind.ChatCompletions, "https://api.openai.com/v1", "gpt-5.4");
        Assert.False(FastModeWindow.Supports(route, (FastMode)42));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FastModeWindow((FastMode)42, false));
    }
}
