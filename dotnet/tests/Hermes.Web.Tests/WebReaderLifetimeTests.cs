using Hermes.Core;

namespace Hermes.Web.Tests;

public sealed partial class WebToolsTests
{
    [Theory]
    [InlineData("denied")]
    [InlineData("error")]
    [InlineData("timeout")]
    [InlineData("listener")]
    public async Task RejectedReaderReviewCannotMoveScrollOrExposeText(string result)
    {
        using var reader = await ConnectAsync();
        using var initial = await AttachAsync(reader);
        _send = (_, _) => Response(new string('x', 4000) + "Later page text");
        var prior = await ViewAsync(initial, Navigate());
        using var current = await AttachAsync(reader, (_, _) => result switch
        {
            "denied" => Task.FromResult(false),
            "error" => throw new InvalidOperationException(Secret),
            "timeout" => Task.FromException<bool>(new OperationCanceledException(Secret)),
            _ => Task.FromException<bool>(new IOException(Secret))
        });
        Withheld(await current.ExecuteAsync(Scroll(), TestToken));
        Assert.Contains("Later page text", _reviews.Last().Details);
        Assert.Equal(prior.GetRawText(), (await ViewAsync(initial, Browse("snapshot"))).GetRawText());
        Assert.Single(_sent);
    }

    [Theory]
    [InlineData("address")]
    [InlineData("snapshot")]
    public async Task ReaderDisconnectRetiresUncooperativeApprovalsAndAllWaiters(string phase)
    {
        using var reader = await ConnectAsync();
        using var initial = await AttachAsync(reader);
        _send = (_, _) => Response("Any proposed content");
        await ViewAsync(initial, Navigate());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Wait(ApprovalRequest request, CancellationToken token)
        {
            started.TrySetResult();
            return decision.Task;
        }
        var active = phase == "address"
            ? new ReaderTurn(reader, () => [Secret], Approve)
            : new ReaderTurn(reader, () => [Secret], Wait);
        using var turn = await WebTools.OpenAsync(_home.FullName, phase == "address" ? Wait : Approve, TestToken, [Secret], active);
        var navigation = turn.ExecuteAsync(Navigate(Url + "2"), TestToken);
        await started.Task.WaitAsync(TestTimeout, TestToken);
        var queued = initial.ExecuteAsync(Browse("back"), TestToken);
        Assert.False(queued.IsCompleted);
        reader.Dispose();
        Assert.True(reader.Closed);
        Assert.False(turn.ReaderAttached);
        Assert.False(initial.ReaderAttached);
        Assert.Equal(0, reader.PageCount);
        Withheld(await navigation.WaitAsync(TestTimeout, TestToken));
        Withheld(await queued.WaitAsync(TestTimeout, TestToken));
        decision.SetResult(true);
        Withheld(await turn.ExecuteAsync(Navigate(), TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AttachAsync(reader));
        Assert.Equal(phase == "address" ? 1 : 2, _sent.Count);
        Assert.Equal(0, reader.PageCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledReaderReviewLeavesEarlierPageWhileAnotherTurnWaits(bool disposeTurn)
    {
        using var reader = await ConnectAsync();
        using var initial = await AttachAsync(reader);
        _send = (request, _) => Response(request.RequestUri!.AbsolutePath);
        await ViewAsync(initial, Navigate());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var active = await AttachAsync(reader, (_, _) =>
        {
            started.TrySetResult();
            return decision.Task;
        });
        var proposal = active.ExecuteAsync(Navigate(Url + "2"), cancel.Token);
        await started.Task.WaitAsync(TestTimeout, TestToken);
        var waiting = ViewAsync(initial, Browse("snapshot"));
        Assert.False(waiting.IsCompleted);
        if (disposeTurn)
        {
            active.Dispose();
            Withheld(await proposal.WaitAsync(TestTimeout, TestToken));
        }
        else
        {
            await cancel.CancelAsync();
            var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => proposal.WaitAsync(TestTimeout, TestToken));
            Assert.Equal(cancel.Token, stopped.CancellationToken);
        }
        var restored = await waiting.WaitAsync(TestTimeout, TestToken);
        Assert.Equal("/guide", Text(restored));
        decision.SetResult(true);
        Assert.Equal(1, reader.PageCount);
        Assert.False(reader.Closed);
        Assert.Equal("/guide", Text(await ViewAsync(initial, Browse("snapshot"))));
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task AttachedTurnsSerializeNavigationAndInvalidateAQueuedClickAfterReview()
    {
        using var reader = await ConnectAsync();
        using var initial = await AttachAsync(reader);
        _send = (_, _) => Response("<a href='/next'>Continue</a>", "text/html");
        var clicked = Click(Reference(await ViewAsync(initial, Navigate())));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var other = await AttachAsync(reader, (_, _) =>
        {
            started.TrySetResult();
            return decision.Task;
        });
        var first = other.ExecuteAsync(clicked, TestToken);
        await started.Task.WaitAsync(TestTimeout, TestToken);
        var second = initial.ExecuteAsync(clicked, TestToken);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, reader.PageCount);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var third = other.ExecuteAsync(Navigate(Url + "3"), cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third.WaitAsync(TestTimeout, TestToken));
        decision.SetResult(true);
        Assert.False((await first.WaitAsync(TestTimeout, TestToken)).IsError);
        Withheld(await second.WaitAsync(TestTimeout, TestToken));
        Assert.Equal(2, reader.PageCount);
        Assert.Equal(2, _reviews.Count);
        Assert.Equal(2, _prompts.Count);
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task DisconnectWhileReadingSignalsTheHandlerAndCannotPublishLateContent()
    {
        using var reader = await ConnectAsync();
        using var turn = await AttachAsync(reader);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _send = async (_, token) =>
        {
            started.TrySetResult();
            using var registration = token.Register(() => cancelled.TrySetResult());
            await cancelled.Task.WaitAsync(TestTimeout, TestToken);
            return await Response("This was too late");
        };
        var navigation = turn.ExecuteAsync(Navigate(), TestToken);
        await started.Task.WaitAsync(TestTimeout, TestToken);
        reader.Dispose();
        await cancelled.Task.WaitAsync(TestTimeout, TestToken);
        Withheld(await navigation.WaitAsync(TestTimeout, TestToken));
        Assert.Empty(_reviews);
        Assert.Equal(0, reader.PageCount);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task CancellationOrDisposalInsideTheLastCallbackWinsOverPublication()
    {
        using var reader = await ConnectAsync();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        _send = (_, _) => Response("No approved result");
        using var first = await AttachAsync(reader, (_, _) =>
        {
            cancel.Cancel();
            return Task.FromResult(true);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.ExecuteAsync(Navigate(), cancel.Token));
        Assert.Equal(0, reader.PageCount);
        var disconnect = false;
        using var second = await AttachAsync(reader, (_, _) =>
        {
            disconnect = true;
            return Task.FromResult(true);
        }, () =>
        {
            if (disconnect)
                reader.Dispose();
            return [Secret];
        });
        Withheld(await second.ExecuteAsync(Navigate(), TestToken));
        Assert.True(reader.Closed);
        Assert.Equal(0, reader.PageCount);
        Assert.Equal(2, _reviews.Count);
    }
}
