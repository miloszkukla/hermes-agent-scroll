using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Hermes.Portal.Tests;

/// <summary>In-process HTTP fixtures. None of the handlers has a network transport.</summary>
internal static class Fixture
{
    internal const string DeviceUrl = "https://portal.nousresearch.com/api/oauth/device/code";
    internal const string TokenUrl = "https://portal.nousresearch.com/api/oauth/token";
    internal const string VerifyUrl = "https://portal.nousresearch.com/device";
    internal const string Invoke = "inference:invoke";
    internal const string PrivateCode = "PRIVATE_DEVICE+a/b=";
    internal const string PublicCode = "TEXT-1234";
    internal const string Refresh = "TEST_ONLY_REFRESH";
    internal const string Next = "TEST_ONLY_ROTATED";
    internal const string Complete = VerifyUrl + "?user_code=" + PublicCode;

    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static HttpResponseMessage Reply(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    internal static HttpResponseMessage Device(int seconds = 600, string url = Complete, string user = PublicCode,
        string portal = VerifyUrl, string device = PrivateCode) => Reply(new
        {
            device_code = device, user_code = user, verification_uri = portal,
            verification_uri_complete = url, expires_in = seconds, interval = 3
        });

    internal static string Jwt(object claims) =>
        "TEST." + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims)) + ".FIXTURE";

    internal static readonly string Access = Jwt(new { scope = Invoke, sub = "first" });
    internal static readonly string Rotated = Jwt(new { scp = new[] { Invoke }, sub = "rotated" });

    internal static HttpResponseMessage Grant(string? access = null, string? refresh = Refresh, int ttl = 900) => Reply(new
    {
        access_token = access ?? Access, refresh_token = refresh, token_type = "Bearer", expires_in = ttl,
        inference_base_url = "https://untrusted.invalid/v1"
    });

    internal static HttpResponseMessage Error(string error, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        Reply(new { error, error_description = "unsafe " + Refresh + PrivateCode }, status);

    internal static Handler Login() => new((n, _, _) =>
        Task.FromResult(n == 1 ? Device() : Grant()));

    internal static Handler Models() => new((_, _, _) =>
        Task.FromResult(Reply(new { data = new[] { new { id = "offline" } } })));

    internal static void Safe(Exception error)
    {
        Assert.DoesNotContain(PrivateCode, error.ToString());
        Assert.DoesNotContain(Refresh, error.ToString());
        Assert.DoesNotContain(Access, error.ToString());
        Assert.DoesNotContain("untrusted.invalid", error.ToString());
    }
}

internal sealed record Captured(string Method, string Url, string? Authorization, string? RefreshHeader, string Body)
{
    internal Dictionary<string, string> Fields => Body.Split('&').Select(item => item.Split('=', 2))
        .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair[1]));
}

internal sealed class Handler(Func<int, Captured, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    private int _count;
    internal ConcurrentQueue<Captured> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var call = new Captured(request.Method.Method, request.RequestUri!.AbsoluteUri,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("x-nous-refresh-token", out var headers) ? headers.Single() : null,
            request.Content == null ? "" : await request.Content.ReadAsStringAsync(token));
        Requests.Enqueue(call);
        var response = await send(Interlocked.Increment(ref _count), call, token);
        response.RequestMessage = request;
        return response;
    }
}

/// <summary>Advance the same monotonic clock that drives polling, expiry and cancellation timers.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly HashSet<Timer> _timers = [];
    private readonly Channel<TimeSpan> _created = Channel.CreateUnbounded<TimeSpan>();
    private long _ticks;
    private static readonly DateTimeOffset Start = new(2040, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => Start.AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    internal async Task WaitForDelayAsync(int seconds)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Fixture.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        while (await _created.Reader.ReadAsync(limit.Token) != TimeSpan.FromSeconds(seconds)) { }
    }

    internal void Advance(int seconds)
    {
        Timer[] ready;
        lock (_gate)
        {
            Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
            ready = _timers.Where(timer => timer.Due <= _ticks).OrderBy(timer => timer.Due).ToArray();
            foreach (var timer in ready) _timers.Remove(timer);
        }
        foreach (var timer in ready) timer.Fire();
    }

    private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        internal long Due { get; private set; }
        private bool _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException("Only one-shot timers are used.");
            lock (clock._gate)
            {
                if (_disposed) return false;
                if (dueTime == Timeout.InfiniteTimeSpan) clock._timers.Remove(this);
                else
                {
                    Due = clock._ticks + dueTime.Ticks;
                    clock._timers.Add(this);
                    clock._created.Writer.TryWrite(dueTime);
                }
                return true;
            }
        }

        internal void Fire()
        {
            lock (clock._gate)
                if (_disposed) return;
            callback(state);
        }

        public void Dispose()
        {
            lock (clock._gate)
            {
                _disposed = true;
                clock._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
