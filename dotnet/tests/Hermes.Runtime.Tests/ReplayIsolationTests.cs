using System.Net;
using System.Text.Json;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed partial class ReasoningReplayTests
{
    [Theory]
    [InlineData("https://proxy.example.test/v1")]
    [InlineData("https://api.openai.com.proxy.example.test/v1")]
    [InlineData("https://api.openai.com:8443/v1")]
    [InlineData("http://127.0.0.1:8080/v1")]
    public async Task CompatibleResponsesRoutesReceiveNoUnsupportedInclude(string endpoint)
    {
        using var wire = new ProviderFixture();
        wire.AddJson(Response("supplied-by-compatible-endpoint"));
        wire.AddJson(Reply(ProviderKind.Responses));
        await new Turn().Run(wire.Provider(ProviderKind.Responses, endpoint));
        Assert.All(wire.Requests, request => Assert.False(request.Body.TryGetProperty("include", out _)));
        Assert.Contains("supplied-by-compatible-endpoint", wire.Requests[1].Body.GetRawText());
    }

    [Theory]
    [InlineData(ProviderKind.Anthropic, "summary")]
    [InlineData(ProviderKind.Anthropic, "input")]
    [InlineData(ProviderKind.Anthropic, "steering")]
    [InlineData(ProviderKind.Responses, "summary")]
    [InlineData(ProviderKind.Responses, "input")]
    [InlineData(ProviderKind.Responses, "steering")]
    public async Task PrefixChangesInvalidatePrivateReplayEvenIfCallIdsStillMatch(ProviderKind kind, string change)
    {
        using var wire = new ProviderFixture();
        var provider = wire.Provider(kind, kind == ProviderKind.Anthropic ? Anthropic : OpenAI);
        wire.AddJson(kind == ProviderKind.Anthropic ? Claude("private-state") : Response("private-state"));
        wire.AddJson(Reply(kind));
        var turn = new Turn();
        await turn.Run(provider, (messages, _) =>
        {
            if (messages.Count == 2) return Task.FromResult(messages);
            var revised = messages.ToArray();
            switch (change)
            {
                case "summary":
                    revised[1] = new("user", "Summary after compaction");
                    break;
                case "input":
                    var original = Assert.Single(revised[2].ToolCalls!);
                    revised[2] = revised[2] with { ToolCalls = [original with { Arguments = """{"name":"changed"}""" }] };
                    break;
                case "steering":
                    revised = [.. revised, new("user", "Steering message")];
                    break;
            }
            return Task.FromResult<IReadOnlyList<ChatMessage>>(revised);
        });
        Assert.Single(turn.Effects);
        Assert.DoesNotContain("private", wire.Requests[1].Body.GetRawText());
        Assert.Contains("tool-a", wire.Requests[1].Body.GetRawText());
    }

    [Fact]
    public async Task SwitchingProvidersRetainsActionsAndDiscardsIssuerState()
    {
        using var primary = new ProviderFixture();
        using var fallback = new ProviderFixture();
        primary.AddJson(Response("private-primary"));
        primary.AddJson("{}", HttpStatusCode.BadGateway);
        fallback.AddJson(Response("private-fallback", "tool-b"));
        fallback.AddJson(Reply(ProviderKind.Responses));
        var provider = new FallbackChatProvider(primary.Provider(ProviderKind.Responses, OpenAI, "gpt-5"),
            "gpt-5", [new(ProviderKind.Responses, OpenAI, "gpt-5")],
            options => fallback.Provider(options.Kind, options.BaseUrl, options.Model), (_, _) => Task.FromResult(true));
        var turn = new Turn();
        await turn.Run(provider);
        Assert.Equal(["tool-a", "tool-b"], turn.Effects.Select(call => call.Id));
        Assert.Contains("private-primary", primary.Requests[1].Body.GetRawText());
        Assert.All(fallback.Requests, request => Assert.DoesNotContain("private-primary", request.Body.GetRawText()));
        Assert.Contains("tool-a", fallback.Requests[0].Body.GetRawText());
        Assert.Contains("private-fallback", fallback.Requests[1].Body.GetRawText());
        Assert.DoesNotContain("private", JsonSerializer.Serialize(turn.Rows));
    }

    [Fact]
    public async Task ConcurrentTurnsWithTheSamePromptAndCallIdDoNotShareState()
    {
        using var wire = new ProviderFixture();
        var provider = wire.Provider(ProviderKind.Responses, OpenAI);
        wire.AddJson(Response("opaque-first"));
        wire.AddJson(Response("opaque-second"));
        wire.AddJson(Reply(ProviderKind.Responses));
        wire.AddJson(Reply(ProviderKind.Responses));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Turn();
        var held = first.Run(provider, execute: async (_, token) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(token);
            return new ToolResult("ok");
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await new Turn().Run(provider);
        }
        finally
        {
            release.SetResult();
            await held;
        }
        var a = wire.Requests[3].Body.GetRawText();
        var b = wire.Requests[2].Body.GetRawText();
        Assert.Contains("opaque-first", a);
        Assert.DoesNotContain("opaque-second", a);
        Assert.Contains("opaque-second", b);
        Assert.DoesNotContain("opaque-first", b);

        // A later turn can resume precisely that prefix but must never recover the old sealed item.
        wire.AddJson(Reply(ProviderKind.Responses));
        await new Turn().Run(provider, history: [.. Prompt, .. first.Rows.Take(2)]);
        Assert.DoesNotContain("opaque-", wire.Requests[4].Body.GetRawText());
    }

    [Theory]
    [InlineData(ProviderKind.Responses, false)]
    [InlineData(ProviderKind.Responses, true)]
    [InlineData(ProviderKind.Anthropic, false)]
    [InlineData(ProviderKind.Anthropic, true)]
    public async Task OversizeStateStopsBeforeDispatchAndNeverLeaksToDiagnostics(ProviderKind kind, bool cumulative)
    {
        using var wire = new ProviderFixture();
        string blob = "private-" + new string('x', cumulative ? 280_000 : 530_000);
        void Add(string id) => wire.AddJson(kind == ProviderKind.Anthropic ? Claude(blob, id) : Response(blob, id));
        if (cumulative) Add("tool-a");
        Add("tool-b");
        var turn = new Turn();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            turn.Run(wire.Provider(kind, kind == ProviderKind.Anthropic ? Anthropic : OpenAI)));
        Assert.DoesNotContain("private-", error.ToString());
        Assert.DoesNotContain("private-", turn.Display.ToString() + JsonSerializer.Serialize(turn.Rows));
        Assert.Equal(cumulative ? 1 : 0, turn.Effects.Count);
        Assert.Equal(cumulative ? 2 : 1, wire.Requests.Count);
    }
}
