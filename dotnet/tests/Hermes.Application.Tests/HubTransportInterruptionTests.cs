using System.Net;

namespace Hermes.Application.Tests;

public sealed partial class HubTransportTests
{
    private sealed class StalledStream : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> Late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Seen { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Seen = cancellationToken;
            Entered.TrySetResult();
            return new ValueTask<int>(Late.Task);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Closed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    private sealed class Stopped : InvalidOperationException;

    [Fact]
    public async Task BeforeFirstRequestRejectionHasNoIo()
    {
        using Fixture handler = new();
        using MemoryStream target = new();
        var transport = new HubTransport(handler);
        static void Denied() => throw new Stopped();
        await Assert.ThrowsAsync<Stopped>(() => Copy(transport, target, authorize: Denied));
        await Assert.ThrowsAsync<Stopped>(() => transport.SearchAsync("stopped", Denied, Token));
        await Assert.ThrowsAsync<Stopped>(() => transport.InspectAsync(Repository, Denied, Token));
        Assert.Empty(handler.Calls);
        Assert.Equal(0, target.Length);
    }

    [Fact]
    public async Task LosingPermissionBetweenResponsesPreventsTheDeliveryRequest()
    {
        bool authorized = true;
        using Fixture handler = new((_, _) =>
        {
            authorized = false;
            return Task.FromResult(Redirect());
        });
        using MemoryStream target = new();
        await Assert.ThrowsAsync<Stopped>(() => Copy(new HubTransport(handler), target, authorize: () =>
        {
            if (!authorized) throw new Stopped();
        }));
        Assert.Single(handler.Calls);
        Assert.Equal(0, target.Length);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("progress")]
    [InlineData("eof")]
    public async Task EachReadAndWriteRequiresContinuingPermission(string stop)
    {
        bool authorized = true;
        using Chunks stream = new(Bytes, 8, count =>
        {
            if (stop == "after" && count == 2 || stop == "eof" && count == 3) authorized = false;
        });
        using Fixture handler = new((_, _) =>
        {
            if (stop == "before") authorized = false;
            return Task.FromResult(Body(stream, Bytes.Length));
        });
        using MemoryStream target = new();
        void Guard()
        {
            if (!authorized) throw new Stopped();
        }
        List<long> totals = [];
        await Assert.ThrowsAsync<Stopped>(() => Copy(new HubTransport(handler), target, authorize: Guard, progress: bytes =>
        {
            totals.Add(bytes);
            if (stop == "progress") authorized = false;
        }));
        Assert.Equal(stop switch { "before" => 0, "progress" => 1, "after" => 2, _ => 3 }, stream.Reads);
        Assert.Equal(stop switch { "before" => 0, "eof" => Bytes.Length, _ => 8 }, target.Length);
        Assert.Equal(target.Length, totals.LastOrDefault());
        Assert.True(stream.Disposed);
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("redirect")]
    [InlineData("body")]
    [InlineData("progress")]
    public async Task CallerCancellationWinsWithoutReplay(string point)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var selected = Build();
        using Chunks input = new(Bytes, after: _ =>
        {
            if (point == "body") stop.Cancel();
        });
        using Fixture handler = new((_, _) =>
        {
            if (point == "redirect")
            {
                stop.Cancel();
                return Task.FromResult(Redirect());
            }
            return Task.FromResult(Body(input, Bytes.Length));
        });
        if (point == "before") stop.Cancel();
        using MemoryStream target = new();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new HubTransport(handler).CopyAsync(selected, selected.Members[0], target, Allowed, _ =>
            {
                if (point == "progress") stop.Cancel();
            }, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(point == "progress" ? 8 : 0, target.Length);
        Assert.Equal(point == "before" ? 0 : 1, handler.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BoundedWaitForHeadersAndLateResponseDisposal(bool cancel)
    {
        TaskCompletionSource<HttpResponseMessage> stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        CancellationToken observed = default;
        using Fixture handler = new((_, ct) =>
        {
            observed = ct;
            return stalled.Task;
        });
        var transport = new HubTransport(handler, headers: TimeSpan.FromMilliseconds(cancel ? 5000 : 80));
        var request = transport.SearchAsync("fixture", Allowed, stop.Token);
        if (cancel) stop.Cancel();
        var error = await Record.ExceptionAsync(() => request.WaitAsync(TimeSpan.FromSeconds(2), Token));
        if (cancel) Assert.IsType<OperationCanceledException>(error);
        else Assert.IsType<TimeoutException>(error);
        Assert.True(observed.IsCancellationRequested);
        using StalledStream orphan = new();
        stalled.SetResult(Body(orphan, 2, "application/json"));
        await orphan.Closed.Task.WaitAsync(TimeSpan.FromSeconds(2), Token);
        Assert.False(orphan.Entered.Task.IsCompleted);
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("overall")]
    [InlineData("cancel")]
    public async Task UncooperativeReadCannotDelayCancellationOrPublishLateBytes(string reason)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using StalledStream stalled = new();
        using Fixture handler = new(Body(stalled, Bytes.Length));
        using MemoryStream output = new();
        var transport = new HubTransport(handler,
            idle: TimeSpan.FromMilliseconds(reason == "idle" ? 100 : 6000),
            overall: TimeSpan.FromMilliseconds(reason == "overall" ? 100 : 6000));
        var build = Build();
        List<long> totals = [];
        var work = transport.CopyAsync(build, build.Members[0], output, Allowed, totals.Add, stop.Token);
        await stalled.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        if (reason == "cancel") stop.Cancel();
        var error = await Record.ExceptionAsync(() => work.WaitAsync(TimeSpan.FromSeconds(3), Token));
        if (reason == "cancel") Assert.IsType<OperationCanceledException>(error);
        else Assert.IsType<TimeoutException>(error);
        Assert.True(stalled.Seen.IsCancellationRequested);
        Assert.True(stalled.Closed.Task.IsCompleted);
        stalled.Late.SetResult(Bytes.Length);
        Assert.Empty(totals);
        Assert.Equal(0, output.Length);
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("body")]
    [InlineData("unexpected-cancellation")]
    public async Task UntrustedErrorsCannotCarryTheSignedUrlOutOfTheTransport(string kind)
    {
        const string privateText = "synthetic diagnostic";
        using Chunks stream = new(Bytes, after: _ => throw new IOException(Delivery + privateText));
        using Fixture handler = new((index, _) => index == 0 ? Task.FromResult(Redirect()) : kind switch
        {
            "http" => Task.FromException<HttpResponseMessage>(new HttpRequestException(Delivery + privateText)),
            "body" => Task.FromResult(Body(stream, Bytes.Length)),
            _ => throw new OperationCanceledException(Delivery + privateText)
        });
        using MemoryStream output = new();
        var error = await Assert.ThrowsAsync<IOException>(() => Copy(new HubTransport(handler), output));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Storage, error.ToString());
        Assert.DoesNotContain("opaque-fixture", error.ToString());
        Assert.DoesNotContain(privateText, error.ToString());
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal(0, output.Length);
    }
}
