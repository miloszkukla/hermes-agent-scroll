using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private sealed class DelayedSideProvider : IChatProvider
    {
        internal readonly TaskCompletionSource Entered = Signal();
        internal readonly TaskCompletionSource Release = Signal();
        internal readonly TaskCompletionSource Ended = Signal();
        internal CancellationToken SawCancellation;
        internal int Calls;

        public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            SawCancellation = cancellationToken;
            onUsage?.Invoke(new(10, 4, 3));
            Entered.TrySetResult();
            try
            {
                // Simulate a provider that reports a second usage block and an answer even after cancellation.
                await Release.Task.ConfigureAwait(false);
                onUsage?.Invoke(new(900, 100, 25));
                return new("assistant", "Late answer");
            }
            finally { Ended.TrySetResult(); }
        }
    }

    [Fact]
    public async Task SideQuestionLimitsOnePerChatAndFourPerHostAndReleasesCompletedSlots()
    {
        var ids = Enumerable.Range(1, 5).Select(_ => _host.CreateChat().Id).ToArray();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var release = Signal();
        _provider.Respond = async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return new("assistant", "One result");
        };
        var first = _host.AskSideQuestionAsync(ids[0], "First", lifetime.Token);
        Assert.Throws<SideQuestionBusyException>(() => { _ = _host.AskSideQuestionAsync(ids[0], "Duplicate", lifetime.Token); });
        Assert.Throws<KeyNotFoundException>(() => { _ = _host.AskApiSideQuestionAsync(ids[0], null, "Private", lifetime.Token); });
        var others = ids.Skip(1).Take(3).Select(id => _host.AskSideQuestionAsync(id, "In parallel", lifetime.Token)).ToArray();
        Assert.Throws<SideQuestionBusyException>(() => { _ = _host.AskSideQuestionAsync(ids[4], "Excess", lifetime.Token); });
        release.SetResult();
        var answers = await Task.WhenAll([first, .. others]);
        Assert.All(answers, text => Assert.Equal("One result", text));
        Assert.Equal(4, _provider.Requests.Count);
        Assert.Equal("One result", await _host.AskSideQuestionAsync(ids[0], "Afterward", lifetime.Token));
        Assert.Equal(5, _host.Store.Usage().Requests);
        Assert.All(ids, id => Assert.Empty(_host.Store.Messages(id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SideQuestionStopsWaitingButRetainsTheSlotForANonCooperativeRequest(bool timeout)
    {
        var provider = new DelayedSideProvider();
        using var host = new AgentHost(new Profile(_root.FullName, "slow"), _ => provider)
        {
            SideQuestionTimeout = TimeSpan.FromSeconds(timeout ? 2 : 30)
        };
        host.Configure(new Preferences { Model = "pinned" });
        var chat = host.CreateChat();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var side = host.AskSideQuestionAsync(chat.Id, "One call", caller.Token);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            if (timeout)
                await Assert.ThrowsAsync<TimeoutException>(() => side.WaitAsync(TimeSpan.FromSeconds(10), Token));
            else
            {
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => side.WaitAsync(TimeSpan.FromSeconds(5), Token));
            }
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.False(provider.Ended.Task.IsCompleted);
            Assert.Throws<SideQuestionBusyException>(() => { _ = host.AskSideQuestionAsync(chat.Id, "Again", Token); });
            Assert.Equal(1, provider.Calls);
        }
        finally { provider.Release.TrySetResult(); }
        await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(1, host.Store.Usage().Requests);
        Assert.Equal(new TokenUsage(10, 4, 3), host.Store.Usage().Totals);
        Assert.Empty(host.Store.Messages(chat.Id));
    }

    [Fact]
    public async Task SideQuestionReturnsControlEvenIfAProviderCancellationCallbackBlocks()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ready = Signal();
        var stopping = Signal();
        var released = Signal();
        var ended = Signal();
        using var release = new ManualResetEventSlim();
        _provider.Respond = async (_, token) =>
        {
            using var registration = token.Register(() =>
            {
                stopping.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(15), Token);
                released.TrySetResult();
            });
            ready.TrySetResult();
            await released.Task.WaitAsync(Token);
            ended.TrySetResult();
            return new("assistant", "Late");
        };
        var side = _host.AskSideQuestionAsync(_host.CreateChat().Id, "Stop", caller.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var cancel = caller.CancelAsync();
        try
        {
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await cancel.WaitAsync(TimeSpan.FromSeconds(5), Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => side.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.False(ended.Task.IsCompleted);
        }
        finally { release.Set(); }
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Fact]
    public async Task SideQuestionHostShutdownDetachesLateResultsAndClosesNewAdmissions()
    {
        var provider = new DelayedSideProvider();
        var profile = new Profile(_root.FullName, "shutdown");
        var host = new AgentHost(profile, _ => provider);
        host.Configure(new Preferences { Model = "pinned" });
        var id = host.CreateChat().Id;
        var pending = host.AskSideQuestionAsync(id, "One call", Token);
        try
        {
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            host.Dispose();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.True(provider.SawCancellation.IsCancellationRequested);
            Assert.Throws<ObjectDisposedException>(() => { _ = host.AskSideQuestionAsync(id, "Again", Token); });
        }
        finally { provider.Release.TrySetResult(); }
        await provider.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        using var reopened = new AgentHost(profile);
        Assert.Equal(new TokenUsage(10, 4, 3), reopened.Store.Usage().Totals);
        Assert.Empty(reopened.Store.Messages(id));
    }

    [Fact]
    public async Task SideQuestionPauseBetweenAdmissionAndDispatchHoldsTheRequest()
    {
        var profile = new Profile(_root.FullName, "pause");
        var pause = new DispatchPause(profile);
        using var host = new AgentHost(profile, _ =>
        {
            pause.Engage("Private stop detail");
            return _provider;
        });
        host.Configure(new Preferences { Model = "fixture" });
        var chat = host.CreateChat();
        var error = await Assert.ThrowsAsync<DispatchPausedException>(() => host.AskSideQuestionAsync(chat.Id, "Why?", Token));
        Assert.DoesNotContain("Private stop detail", error.ToString());
        Assert.Empty(_provider.Requests);
        Assert.Empty(host.Store.Messages(chat.Id));
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("attachment")]
    [InlineData("error")]
    [InlineData("empty")]
    [InlineData("control")]
    [InlineData("oversized")]
    [InlineData("byte-cap")]
    [InlineData("wrong-role")]
    [InlineData("sensitive-failure")]
    public async Task SideQuestionNeverExecutesToolsOrPublishesUnsafeProviderOutput(string scenario)
    {
        _host.Configure(_host.Settings with { Fallbacks = new(Spare()) });
        var chat = _host.CreateChat(workspace: _workspace);
        _provider.Respond = (_, _) => Task.FromResult(scenario switch
        {
            "tool" => new ChatMessage("assistant", "Untrusted partial", [new("id", "write_file", """{"path":"bypass.md"}""")]),
            "attachment" => new("assistant", "Untrusted partial", Attachments: [new("private", "image/png", "ZQ==")]),
            "error" => new("assistant", "Untrusted failure", IsError: true),
            "empty" => new("assistant", " "),
            "control" => new("assistant", "\u001b[0mUntrusted"),
            "oversized" => new("assistant", new string('x', 16385)),
            "byte-cap" => new("assistant", new string('界', 11000)),
            "wrong-role" => new("system", "Untrusted instructions"),
            _ => throw new HttpRequestException("Untrusted provider body", null, System.Net.HttpStatusCode.ServiceUnavailable)
        });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => _host.AskSideQuestionAsync(chat.Id, "Explain", Token));
        Assert.DoesNotContain("Untrusted", failure.ToString());
        Assert.Null(failure.InnerException);
        Assert.Single(_routes);
        Assert.Empty(Assert.Single(_provider.Requests).Tools);
        Assert.Empty(_host.Store.Messages(chat.Id));
        Assert.Empty(Directory.GetFiles(_workspace));
    }
}
