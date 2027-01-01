using System.Net;
using System.Net.Sockets;
using Hermes.Core;
using static Hermes.Runtime.Tests.ProviderFixture;

namespace Hermes.Runtime.Tests;

public sealed class FallbackProviderTests
{
    private delegate Task<ChatMessage> Step(Action<string> text, Action<TokenUsage>? usage, CancellationToken token);

    private sealed class Script(params Step[] steps) : IChatProvider
    {
        public readonly List<IReadOnlyList<ChatMessage>> Requests = [];
        public readonly List<IReadOnlyList<ToolDefinition>> Definitions = [];

        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
            Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(messages);
            Definitions.Add(tools);
            return steps[Requests.Count - 1](onText, onUsage, cancellationToken);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Task<bool> Approve(int _, CancellationToken token) => Task.FromResult(true);
    private static Task<bool> Unexpected(int _, CancellationToken token) =>
        throw new Xunit.Sdk.XunitException("A provider switch was not expected.");
    private static HttpRequestException Status(int code) => new("Synthetic status", null, (HttpStatusCode)code);
    private static Step Fail(Exception error) => (_, _, _) => Task.FromException<ChatMessage>(error);
    private static Step Reply(string text, string? call = null) => (emit, usage, _) =>
    {
        if (text.Length != 0) emit(text);
        usage?.Invoke(new TokenUsage(3, 5));
        return Task.FromResult(new ChatMessage("assistant", text,
            call == null ? null : [new ToolCall(call, "read_file", $$"""{"path":"{{call}}.md"}""")]));
    };

    private static ProviderOptions Option(string name) => new(ProviderKind.ChatCompletions, "https://fixture.test", name);
    private static Task<ChatMessage> Run(FallbackChatProvider provider, Action<string>? text = null,
        Action<TokenUsage>? usage = null, CancellationToken? token = null) =>
        provider.CompleteAsync(Prompt, Tools, text ?? (_ => { }), usage, token ?? Token);

    [Theory]
    [InlineData(429)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task SwitchesOnApprovedStatusAndIgnoresLaterChangesToTheConfiguredList(int status)
    {
        var primary = new Script(Fail(Status(status)));
        var fallback = new Script(Reply("ready"));
        var route = Option("backup");
        var options = new[] { route };
        var order = new List<string>();
        var provider = new FallbackChatProvider(primary, "main", options, selected =>
        {
            Assert.Same(route, selected);
            order.Add("created");
            return fallback;
        }, (index, token) =>
        {
            Assert.Equal(0, index);
            Assert.Equal(Token, token);
            order.Add("approved");
            return Task.FromResult(true);
        });
        options[0] = Option("replaced");
        var result = await Run(provider, order.Add, _ => order.Add(provider.ActiveModel));
        Assert.Equal("ready", result.Content);
        Assert.Equal(["approved", "created", "ready", "backup"], order);
        Assert.Equal(1, provider.ActiveIndex);
        Assert.Same(Assert.Single(primary.Requests), Assert.Single(fallback.Requests));
        Assert.Same(Assert.Single(primary.Definitions), Assert.Single(fallback.Definitions));
    }

    [Fact]
    public async Task CustomFallbackGetsPublicHistoryWithoutPriorProviderReasoning()
    {
        var primary = new Script(Fail(Status(502)));
        var fallback = new Script(Reply("ready"), Reply("still ready"));
        var provider = new FallbackChatProvider(primary, "main", [Option("backup")], _ => fallback, Approve);
        ChatMessage[] history = [.. Prompt, new("assistant", "visible", Reasoning: "private"), new("user", "continue")];
        await provider.CompleteAsync(history, Tools, _ => { }, cancellationToken: Token);
        await provider.CompleteAsync(history, Tools, _ => { }, cancellationToken: Token);
        Assert.Equal("private", Assert.Single(primary.Requests)[2].Reasoning);
        Assert.Equal("private", history[2].Reasoning);
        Assert.Equal(2, fallback.Requests.Count);
        Assert.All(fallback.Requests, rows =>
        {
            Assert.Null(rows[2].Reasoning);
            Assert.Equal("visible", rows[2].Content);
            Assert.Equal(history[3], rows[3]);
        });
    }

    [Fact]
    public async Task OnlyConfirmedPreConnectionErrorsAreEligible()
    {
        Exception[] errors =
        [
            new HttpRequestException(HttpRequestError.NameResolutionError),
            new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused",
                new SocketException((int)SocketError.ConnectionRefused))
        ];
        foreach (var error in errors)
        {
            var provider = new FallbackChatProvider(new Script(Fail(error)), "main", [Option("backup")],
                _ => new Script(Reply("recovered")), Approve);
            Assert.Equal("recovered", (await Run(provider)).Content);
        }
    }

    [Fact]
    public async Task AmbiguousTransportPolicyAndProtocolFailuresNeverFailOver()
    {
        Exception[] errors =
        [
            new HttpRequestException("Temporary failure"),
            new HttpRequestException(HttpRequestError.ConnectionError),
            new HttpRequestException(HttpRequestError.ConnectionError, "reset", new SocketException((int)SocketError.ConnectionReset)),
            new HttpRequestException(HttpRequestError.SecureConnectionError),
            new HttpRequestException(HttpRequestError.ResponseEnded),
            new HttpRequestException(HttpRequestError.NameResolutionError, "mixed", null, HttpStatusCode.Forbidden),
            new TimeoutException(), new OperationCanceledException(), new IOException(), new InvalidDataException(),
            .. new[] { 302, 307, 400, 401, 402, 403, 404, 408, 409, 413, 422, 500, 501, 505, 529 }.Select(Status)
        ];
        foreach (var error in errors)
        {
            var provider = new FallbackChatProvider(new Script(Fail(error)), "main", [Option("other")],
                _ => throw new InvalidOperationException(), Unexpected);
            Assert.Same(error, await Record.ExceptionAsync(() => Run(provider)));
            Assert.Equal(0, provider.ActiveIndex);
        }
    }

    [Theory]
    [InlineData("text")]
    [InlineData("usage")]
    [InlineData("unobserved-usage")]
    [InlineData("callback")]
    public async Task AnyPublishedOutputOrUsageClosesTheReplayWindow(string kind)
    {
        var failure = Status(503);
        var primary = new Script((emit, usage, _) =>
        {
            if (kind is "text" or "callback") emit("partial");
            else usage?.Invoke(new TokenUsage(0, 0));
            throw failure;
        });
        var provider = new FallbackChatProvider(primary, "main", [Option("backup")],
            _ => throw new InvalidOperationException(), Unexpected);
        int emitted = 0, counted = 0;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Run(provider, _ =>
        {
            emitted++;
            if (kind == "callback") throw failure;
        }, kind == "unobserved-usage" ? null : _ => counted++));
        Assert.Same(failure, error);
        Assert.Equal(kind is "text" or "callback" ? 1 : 0, emitted);
        Assert.Equal(kind == "usage" ? 1 : 0, counted);
        Assert.Equal("main", provider.ActiveModel);
    }

    [Fact]
    public async Task FreshGenerationCanSwitchWithoutRepeatingAnEarlierToolAndStaysOnTheApprovedProvider()
    {
        var primary = new Script(Reply("", "first"), Fail(Status(502)));
        var fallback = new Script(Reply("", "second"), Reply("completed"));
        var provider = new FallbackChatProvider(primary, "main", [Option("backup")], _ => fallback, Approve);
        var tools = new List<string>();
        var billed = new List<string>();
        var rows = new List<ChatMessage>();
        var result = await new AgentLoop(provider).RunAsync(Prompt, Tools, (call, _) =>
        {
            tools.Add(call.Id);
            return Task.FromResult(new ToolResult("Receipt " + call.Id));
        }, row => { rows.Add(row); return Task.CompletedTask; }, _ => { }, onUsage: _ => billed.Add(provider.ActiveModel),
            cancellationToken: Token);

        Assert.Equal(["first", "second"], tools);
        Assert.Equal(["main", "backup", "backup"], billed);
        Assert.Equal("Receipt first", fallback.Requests[0].Last().Content);
        Assert.Equal("Receipt second", fallback.Requests[1].Last().Content);
        Assert.Equal("completed", result.Content);
        Assert.Equal(5, rows.Count);
        Assert.Equal(2, primary.Requests.Count);
        Assert.Equal(2, fallback.Requests.Count);
    }

    [Fact]
    public async Task AChainIsFiniteAndNeverReturnsToAnEarlierRoute()
    {
        var calls = new List<int>();
        var last = Status(504);
        var providers = new[] { new Script(Fail(Status(429))), new Script(Fail(Status(502))), new Script(Fail(last)) };
        var primary = new Script(Fail(Status(503)));
        var provider = new FallbackChatProvider(primary, "primary", [Option("a"), Option("b"), Option("c")],
            _ => providers[calls.Last()], (index, _) => { calls.Add(index); return Task.FromResult(true); });
        Assert.Same(last, await Assert.ThrowsAsync<HttpRequestException>(() => Run(provider)));
        Assert.Equal([0, 1, 2], calls);
        Assert.All(providers.Append(primary), p => Assert.Single(p.Requests));
        Assert.Equal("c", provider.ActiveModel);
        Assert.Equal(3, provider.ActiveIndex);
        Assert.Throws<ArgumentException>(() => new FallbackChatProvider(primary, "primary",
            [Option("a"), Option("b"), Option("c"), Option("d")], _ => primary, Unexpected));

        var disabled = new FallbackChatProvider(new Script(Fail(last)), "primary", [], _ => primary, Unexpected);
        Assert.Same(last, await Assert.ThrowsAsync<HttpRequestException>(() => Run(disabled)));
    }

    [Fact]
    public async Task ADeclineStopsTheChainBeforeCreatingAnotherProvider()
    {
        int created = 0;
        var provider = new FallbackChatProvider(new Script(Fail(Status(502))), "base", [Option("a"), Option("b")],
            _ => { created++; return new Script(); }, (_, _) => Task.FromResult(false));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(provider));
        Assert.Contains("declined", error.Message);
        Assert.Equal(0, created);
        Assert.Equal(0, provider.ActiveIndex);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApprovalAndFactoryErrorsCannotSkipAhead(bool duringApproval)
    {
        int approvals = 0;
        var error = Status(429);
        var provider = new FallbackChatProvider(new Script(Fail(Status(502))), "main", [Option("a"), Option("b")],
            _ => throw error, (_, _) =>
            {
                approvals++;
                return duringApproval ? throw error : Task.FromResult(true);
            });
        Assert.Same(error, await Assert.ThrowsAsync<HttpRequestException>(() => Run(provider)));
        Assert.Equal(1, approvals);
        Assert.Equal(0, provider.ActiveIndex);
    }

    [Fact]
    public async Task CancellationWhileWaitingForApprovalAndAnOverlappingCallCannotStartAFallback()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int created = 0;
        var provider = new FallbackChatProvider(new Script(Fail(Status(503))), "main", [Option("backup")],
            _ => { created++; return new Script(); }, (_, _) => { entered.SetResult(); return approval.Task; });
        var pending = Run(provider, token: cancel.Token);
        await entered.Task.WaitAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(provider));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        approval.SetResult(true);
        Assert.Equal(0, created);
        Assert.Equal("main", provider.ActiveModel);
    }

    [Theory]
    [InlineData("initial")]
    [InlineData("failure")]
    [InlineData("approval")]
    [InlineData("creation")]
    public async Task CancellationWinsEveryTransitionBoundary(string stage)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var fallback = new Script(Reply("unexpected"));
        int approved = 0, created = 0;
        var primary = new Script((_, _, _) =>
        {
            if (stage == "failure") cancel.Cancel();
            throw Status(503);
        });
        var provider = new FallbackChatProvider(primary, "first", [Option("next")], _ =>
        {
            created++;
            if (stage == "creation") cancel.Cancel();
            return fallback;
        }, (_, _) =>
        {
            approved++;
            if (stage == "approval") cancel.Cancel();
            return Task.FromResult(true);
        });
        if (stage == "initial") cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(provider, token: cancel.Token));
        Assert.Equal(stage is "approval" or "creation" ? 1 : 0, approved);
        Assert.Equal(stage == "creation" ? 1 : 0, created);
        Assert.Empty(fallback.Requests);
        Assert.Equal("first", provider.ActiveModel);
    }

    [Fact]
    public async Task StaleCallbacksCannotBeAttributedToTheNewProvider()
    {
        Action<string>? staleText = null;
        Action<TokenUsage>? staleUsage = null;
        var primary = new Script((text, usage, _) =>
        {
            staleText = text;
            staleUsage = usage;
            throw Status(503);
        });
        var provider = new FallbackChatProvider(primary, "main", [Option("backup")],
            _ => new Script(Reply("new")), Approve);
        var visible = new List<string>();
        var usage = new List<TokenUsage>();
        await Run(provider, visible.Add, usage.Add);
        staleText!("old");
        staleUsage!(new TokenUsage(100, 44));
        Assert.Equal(["new"], visible);
        Assert.Equal(new TokenUsage(3, 5), Assert.Single(usage));
    }
}
