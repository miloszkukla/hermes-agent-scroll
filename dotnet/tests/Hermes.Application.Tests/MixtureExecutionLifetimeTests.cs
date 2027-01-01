using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class MixtureExecutionTests
{
    [Theory]
    [InlineData("cancel", "first")]
    [InlineData("cancel", "combine")]
    [InlineData("timeout", "first")]
    [InlineData("timeout", "combine")]
    [InlineData("dispose", "first")]
    [InlineData("dispose", "combine")]
    public async Task UncooperativeProviderCannotReenterOrPublishButItsLateUsageSettles(string cause, string blocked)
    {
        using var host = CreateHost(cause == "timeout" ? TimeSpan.FromSeconds(2) : null);
        var preset = host.Mixtures.Read()!;
        var chat = host.CreateChat();
        host.Store.SaveDraft(chat.Id, "Preserved draft");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _respond = async (call, stream, charge, ct) =>
        {
            if (call.Options.Model != blocked) return await Success(call, stream, charge, ct);
            await using var callback = ct.Register(() => notified.TrySetResult());
            entered.TrySetResult();
            await release.Task.WaitAsync(Token);
            charge(new(200, 30, 80));
            return new("assistant", "Late answer must not appear");
        };
        var work = host.RunMixtureAsync(chat.Id, null, null, "never saved", preset, Approve, lifetime.Token);
        int expected = blocked == "combine" ? 3 : 2;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(12), Token);
            await UntilAsync(() => _host.Store.Mixtures(chat.Id).Single().Requests.Count(r =>
                r.Status == MixtureRequestStatus.Succeeded) == expected - 1);
            Assert.True(_host.ChatInUse(chat.Id));
            Assert.Empty(_host.Store.Messages(chat.Id));
            if (cause == "cancel") await lifetime.CancelAsync();
            else if (cause == "dispose") host.Dispose();
            var result = Assert.IsType<MixtureResult>(await work.WaitAsync(TimeSpan.FromSeconds(10), Token));
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(result.Committed);
            Assert.Null(result.Answer);
            Assert.Contains(cause == "timeout" ? "timed out" : "cancelled", result.Notice);
            Assert.Empty(_host.Store.Messages(chat.Id));
            Assert.True(_host.ChatInUse(chat.Id));
            Assert.Equal(1, _host.Store.Usage().UnknownUsageRequests);
            Assert.Equal("Preserved draft", _host.Store.Get(chat.Id)!.Draft);
            if (cause != "dispose")
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    host.RunMixtureAsync(null, null, "new", "another request", preset, Approve, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(chat.Id));
            Assert.Equal(expected - 1, _reviews.Count);
            Assert.Equal(expected, _requests.Count);
        }
        finally
        {
            release.TrySetResult();
            await UntilAsync(() => !_host.ChatInUse(chat.Id));
        }
        var final = Assert.Single(_host.Store.Mixtures(chat.Id));
        Assert.Equal(cause == "timeout" ? MixtureStatus.Failed : MixtureStatus.Cancelled, final.Status);
        Assert.Equal(MixtureRequestStatus.Failed, final.Requests.Single(r => r.Model == blocked).Status);
        var usage = _host.Store.Usage();
        Assert.Equal(expected, usage.Requests);
        Assert.Equal(0, usage.UnknownUsageRequests);
        Assert.Equal(new TokenUsage(200 + (expected - 1) * 12, 30 + (expected - 1) * 4, 80 + (expected - 1) * 2), usage.Totals);
        Assert.Empty(_host.Store.Messages(chat.Id));
        Assert.Equal("Preserved draft", _host.Store.Get(chat.Id)!.Draft);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!ready()) await Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token);
    }

    [Theory]
    [InlineData("history")]
    [InlineData("queue")]
    [InlineData("rewritten-preset")]
    [InlineData("settings")]
    [InlineData("profile")]
    [InlineData("primary-key")]
    [InlineData("credential")]
    [InlineData("price")]
    public async Task LateSourceOrConversationChangePreventsFinalPublication(string change)
    {
        var chat = _host.CreateChat();
        _respond = (request, stream, usage, token) =>
        {
            if (request.Options.Model == "combine") Change(change, chat.Id);
            return Success(request, stream, usage, token);
        };
        var result = Assert.IsType<MixtureResult>(await RunAsync(chat.Id));
        Assert.False(result.Committed);
        Assert.Null(result.Answer);
        Assert.DoesNotContain(_host.Store.Messages(chat.Id), row => row.Content == "Answer combine");
        Assert.Equal(3, _requests.Count);
        Assert.Equal(new TokenUsage(36, 12, 6), _host.Store.Usage().Totals);
        Assert.Equal(MixtureStatus.Failed, Assert.Single(_host.Store.Mixtures(chat.Id)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseLetsTheAlreadyAdmittedAggregatorFinishButDoesNotOverrideExplicitCancellation(bool cancel)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var chat = _host.CreateChat();
        _respond = async (call, stream, charge, ct) =>
        {
            var answer = await Success(call, stream, charge, ct);
            if (call.Options.Model == "combine")
            {
                _host.Pause.Engage("private reason");
                if (cancel) await lifetime.CancelAsync();
            }
            return answer;
        };
        var result = Assert.IsType<MixtureResult>(
            await _host.RunMixtureAsync(chat.Id, null, null, "question", _preset, Approve, lifetime.Token));
        await UntilAsync(() => !_host.ChatInUse(chat.Id));
        Assert.Equal(!cancel, result.Committed);
        Assert.DoesNotContain("private reason", result.Notice);
        Assert.Equal(cancel ? MixtureStatus.Cancelled : MixtureStatus.Completed, Assert.Single(_host.Store.Mixtures(chat.Id)).Status);
        Assert.Equal(cancel ? 0 : 2, _host.Store.Messages(chat.Id).Count);
        Assert.Equal(new TokenUsage(36, 12, 6), _host.Store.Usage().Totals);
        await Assert.ThrowsAsync<DispatchPausedException>(() => RunAsync(chat.Id));
        Assert.Equal(2, _reviews.Count);
        Assert.Equal(3, _requests.Count);
    }

    [Fact]
    public async Task SlowCancelledReviewCannotAccidentallyDispatchAnAggregator()
    {
        var chat = _host.CreateChat();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = _host.RunMixtureAsync(chat.Id, null, null, "original prompt", _preset, async (request, ct) =>
        {
            await Approve(request, ct);
            if (request.ToolName == "moa_advisors") return true;
            entered.TrySetResult();
            return await release.Task.WaitAsync(Token);
        }, lifetime.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(12), Token);
            await lifetime.CancelAsync();
            var result = Assert.IsType<MixtureResult>(await work.WaitAsync(TimeSpan.FromSeconds(10), Token));
            Assert.False(result.Committed);
            Assert.Equal(2, _requests.Count);
            Assert.Equal(MixtureStatus.Cancelled, Assert.Single(_host.Store.Mixtures(chat.Id)).Status);
        }
        finally
        {
            release.TrySetResult(true);
            await UntilAsync(() => !_host.ChatInUse(chat.Id));
        }
        Assert.Equal(2, _requests.Count);
        Assert.Empty(_host.Store.Messages(chat.Id));
    }
}
