using System.Net;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ReasoningReplayTests
{
    private static string Endpoint(ProviderKind kind) => kind switch
    {
        ProviderKind.Anthropic => Anthropic,
        ProviderKind.Responses => OpenAI,
        _ => Router
    };

    private static string IssuerReply(ProviderKind kind) => kind switch
    {
        ProviderKind.Anthropic => Claude("private-state"),
        ProviderKind.Responses => Response("private-state"),
        _ => ChatReply(PrivateChatMessage("private-state"))
    };

    [Theory]
    [InlineData(Chat, ProviderKind.Responses)]
    [InlineData(Chat, ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Anthropic, Chat)]
    [InlineData(ProviderKind.Anthropic, ProviderKind.Responses)]
    [InlineData(ProviderKind.Responses, Chat)]
    [InlineData(ProviderKind.Responses, ProviderKind.Anthropic)]
    public async Task ProtocolSwitchDiscardsIssuerStateAndKeepsTheToolReceipt(ProviderKind source, ProviderKind destination)
    {
        using var primary = new ProviderFixture();
        using var backup = new ProviderFixture();
        primary.AddJson(IssuerReply(source));
        primary.AddJson("{}", HttpStatusCode.BadGateway);
        backup.AddJson(Reply(destination));
        const string model = "gemini";
        var provider = new FallbackChatProvider(primary.Provider(source, Endpoint(source), model), model,
            [new(destination, Endpoint(destination), model)], options => backup.Provider(options.Kind, options.BaseUrl, model),
            (_, _) => Task.FromResult(true));
        var turn = new Turn();
        await turn.Run(provider);
        Assert.Single(turn.Effects);
        Assert.Contains("private-state", primary.Requests[1].Body.GetRawText());
        var next = Assert.Single(backup.Requests).Body.GetRawText();
        Assert.Contains("tool-a", next);
        Assert.Contains("\"ok\"", next);
        Assert.DoesNotContain("private", next + JsonSerializer.Serialize(turn.Rows) + turn.Display);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Responses)]
    public async Task ToolFreeWrapUpDoesNotRecoverEarlierPrivateState(ProviderKind kind)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(IssuerReply(kind));
        wire.AddJson(Reply(kind));
        var turn = new AgentLoop(wire.Provider(kind, Endpoint(kind)));
        await turn.RunAsync(Prompt, Tools, (_, _) => Task.FromResult(new ToolResult("ok")),
            _ => Task.CompletedTask, _ => { }, maxIterations: 1, cancellationToken: Token);
        var next = wire.Requests[1].Body;
        Assert.False(next.TryGetProperty("tools", out _));
        Assert.DoesNotContain("private", next.GetRawText());
        Assert.Contains("tool-a", next.GetRawText());
    }

    [Fact]
    public async Task ApprovalBoundaryResetsStateEvenIfTheFactoryReusesTheClient()
    {
        using var wire = new ProviderFixture();
        wire.AddJson(IssuerReply(Chat));
        wire.AddJson("{}", HttpStatusCode.BadGateway);
        wire.AddJson(Reply(Chat));
        var client = wire.Provider(Chat, Router);
        var provider = new FallbackChatProvider(client, "test", [new(Chat, Router, "test")],
            _ => client, (_, _) => Task.FromResult(true));
        await new Turn().Run(provider);
        Assert.Contains("private-state", wire.Requests[1].Body.GetRawText());
        Assert.DoesNotContain("private", wire.Requests[2].Body.GetRawText());
    }
}
