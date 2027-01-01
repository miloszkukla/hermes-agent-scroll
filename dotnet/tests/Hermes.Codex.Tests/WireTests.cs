using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Hermes.Codex.Tests;

public sealed partial class WireTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const string Secret = "synthetic-private-diagnostic";

    [Fact]
    public async Task Handshake_and_client_account_calls_use_only_the_isolated_contract()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        Assert.False(wire.TryRead(out _));
        foreach (var (method, p) in new (string, object)[]
        {
            ("account/read", new { refreshToken = false }),
            ("account/login/start", new { type = "chatgptDeviceCode" }),
            ("account/login/cancel", new { loginId = "fixture" }),
            ("account/logout", new { })
        })
        {
            var call = wire.CallAsync(method, p, CancellationToken.None);
            var request = await pipe.NextAsync();
            Assert.Equal(method, request.GetProperty("method").GetString());
            if (method == "account/logout") Assert.False(request.TryGetProperty("params", out _));
            else Assert.Equal(JsonSerializer.Serialize(p), request.GetProperty("params").GetRawText());
            pipe.Send(new { id = request.GetProperty("id"), result = new { ok = true } });
            Assert.True((await call.WaitAsync(Limit, TestContext.Current.CancellationToken)).GetProperty("ok").GetBoolean());
        }
        Assert.False(wire.Completion.IsCompleted);
    }

    [Theory]
    [InlineData("/data/../elsewhere", "unix", "linux", "fixture")]
    [InlineData("/data", "windows", "linux", "fixture")]
    [InlineData("/data", "unix", "macos", "fixture")]
    [InlineData("/data", "unix", "linux", "")]
    [InlineData("/data", "unix", "linux", null)]
    public async Task Invalid_initialization_is_not_acknowledged(string home, string family, string os, string? agent)
    {
        using var pipe = new Pipe();
        var connect = CodexWire.ConnectAsync(pipe, pipe, CancellationToken.None);
        await pipe.NextAsync();
        pipe.Send(new { id = 1, result = new { codexHome = home, platformFamily = family, platformOs = os, userAgent = agent } });
        await ClosedAsync(connect);
        Assert.False(pipe.HasWrites);
    }

    [Theory]
    [InlineData("account/read", """{"refreshToken":true}""")]
    [InlineData("account/login/start", """{"type":"apiKey"}""")]
    [InlineData("account/login/start", """{"type":"chatgptDeviceCode","token":"synthetic-private-diagnostic"}""")]
    [InlineData("account/login/cancel", """{"loginId":""}""")]
    [InlineData("account/logout", """{"token":"x"}""")]
    [InlineData("thread/resume", "{}")]
    [InlineData("command/exec", "{}")]
    [InlineData("initialize", "{}")]
    public async Task No_additional_methods_or_credentials_can_be_sent(string method, string body)
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        using var data = JsonDocument.Parse(body);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await wire.CallAsync(method, data.RootElement, CancellationToken.None));
        Assert.DoesNotContain(Secret, failure.ToString());
        Assert.False(pipe.HasWrites);
    }

    [Fact]
    public async Task Fragmented_utf8_and_coalesced_frames_preserve_early_events_and_cloned_values()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        var call = wire.CallAsync("turn/start", new { }, CancellationToken.None);
        await pipe.NextAsync();
        var read = wire.ReadAsync(CancellationToken.None);
        pipe.SendBytes(Encoding.UTF8.GetBytes("""{"method":"item/agentMessage/delta","params":{"delta":"💫東京"},"emittedAtMs":42}""" + "\r\n"), 1);
        pipe.SendBytes("""
            {"method":"turn/completed","params":{"turn":{"id":"fixture"}}}
            {"id":2,"result":{"turn":{"id":"fixture"}}}

            """u8.ToArray());
        var first = await read.WaitAsync(Limit, TestContext.Current.CancellationToken);
        var result = await call.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.True(wire.TryRead(out var second));
        Assert.False(wire.TryRead(out _));
        Assert.Equal("item/agentMessage/delta", first.Method);
        Assert.Equal("💫東京", first.Params.GetProperty("delta").GetString());
        Assert.Equal("turn/completed", second!.Method);
        Assert.True(JsonElement.DeepEquals(result, second.Params));
        Assert.DoesNotContain("東京", first.ToString());
    }

    [Fact]
    public async Task Reply_correlation_is_by_exact_id_when_an_interrupt_overtakes_a_start()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        var turn = wire.CallAsync("turn/start", new { }, CancellationToken.None);
        var first = await pipe.NextAsync();
        var interrupt = wire.CallAsync("turn/interrupt", new { }, CancellationToken.None);
        var second = await pipe.NextAsync();
        Assert.NotEqual(first.GetProperty("id").GetInt64(), second.GetProperty("id").GetInt64());
        pipe.Send(new { id = second.GetProperty("id"), result = new { interrupted = true } });
        Assert.True((await interrupt.WaitAsync(Limit, TestContext.Current.CancellationToken)).GetProperty("interrupted").GetBoolean());
        Assert.False(turn.IsCompleted);
        pipe.Send(new { id = first.GetProperty("id"), result = new { started = true } });
        Assert.True((await turn.WaitAsync(Limit, TestContext.Current.CancellationToken)).GetProperty("started").GetBoolean());
        pipe.Send(new { id = first.GetProperty("id"), result = new { started = true } });
        await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(() => wire.TryRead(out _));
    }

    [Fact]
    public async Task Aborted_call_reserves_its_id_until_late_reply_and_never_resends()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        using var cancel = new CancellationTokenSource();
        var abandoned = wire.CallAsync("turn/start", new { }, cancel.Token);
        await pipe.NextAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned.WaitAsync(Limit, TestContext.Current.CancellationToken));
        var stop = wire.CallAsync("turn/interrupt", new { }, CancellationToken.None);
        Assert.Equal(3, (await pipe.NextAsync()).GetProperty("id").GetInt32());
        pipe.Send(new { id = 2, result = new { late = true } });
        pipe.Send(new { id = 3, result = new { interrupted = true } });
        Assert.True((await stop.WaitAsync(Limit, TestContext.Current.CancellationToken)).GetProperty("interrupted").GetBoolean());
        await ClosedAsync(wire.CallAsync("turn/start", new { }, CancellationToken.None));
        Assert.False(pipe.HasWrites);
    }

    [Fact]
    public async Task Cancelling_a_receive_does_not_consume_the_next_event_or_start_a_call()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        using var cancel = new CancellationTokenSource();
        var inbox = wire.ReadAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inbox.WaitAsync(Limit, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wire.CallAsync("turn/start", new { }, cancel.Token));
        Assert.False(pipe.HasWrites);
        pipe.Send(new { method = "warning", @params = new { message = Secret } });
        var notice = await wire.ReadAsync(CancellationToken.None).WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Equal("warning", notice.Method);
        Assert.DoesNotContain(Secret, notice.ToString());
    }

    private static async Task ClosedAsync(Task result)
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => result.WaitAsync(Limit, TestContext.Current.CancellationToken));
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(Secret, failure.ToString());
    }

    private sealed class Pipe : Stream
    {
        private readonly Channel<byte[]> _server = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _client = Channel.CreateUnbounded<byte[]>();
        private ReadOnlyMemory<byte> _remaining;
        internal TaskCompletionSource? BlockWriter;
        internal bool ThrowOnWrite;
        internal bool HasWrites => _client.Reader.TryPeek(out _);
        internal void Eof() => _server.Writer.Complete();
        internal void Send(object message) => SendBytes(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n"));

        internal void SendBytes(byte[] bytes, int size = int.MaxValue)
        {
            for (int i = 0; i < bytes.Length; i += size)
                _server.Writer.TryWrite(bytes.AsSpan(i, Math.Min(size, bytes.Length - i)).ToArray());
        }

        internal async Task<JsonElement> NextAsync()
        {
            byte[] frame = await _client.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.Equal((byte)'\n', frame[^1]);
            Assert.Equal(1, frame.Count(c => c == '\n'));
            using var document = JsonDocument.Parse(frame);
            return document.RootElement.Clone();
        }

        internal async Task<CodexWire> ConnectAsync()
        {
            var connect = CodexWire.ConnectAsync(this, this, CancellationToken.None);
            var request = await NextAsync();
            Assert.Equal(1, request.GetProperty("id").GetInt64());
            Assert.Equal("initialize", request.GetProperty("method").GetString());
            var p = request.GetProperty("params");
            Assert.Equal("hermes_native", p.GetProperty("clientInfo").GetProperty("name").GetString());
            var capabilities = p.GetProperty("capabilities");
            Assert.True(capabilities.GetProperty("experimentalApi").GetBoolean());
            Assert.True(capabilities.GetProperty("explicitGatewayOauth").GetBoolean());
            Assert.Equal(2, capabilities.EnumerateObject().Count());
            Send(new { id = 1, result = new { codexHome = "/data", platformFamily = "unix", platformOs = "linux", userAgent = "fixture" } });
            var initialized = await NextAsync();
            Assert.Single(initialized.EnumerateObject());
            Assert.Equal("initialized", initialized.GetProperty("method").GetString());
            return await connect.WaitAsync(Limit, TestContext.Current.CancellationToken);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_remaining.IsEmpty)
            {
                if (!await _server.Reader.WaitToReadAsync(token)) return 0;
                _remaining = await _server.Reader.ReadAsync(token);
            }
            int size = Math.Min(buffer.Length, _remaining.Length);
            _remaining[..size].CopyTo(buffer);
            _remaining = _remaining[size..];
            return size;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            var gate = BlockWriter;
            if (ThrowOnWrite) throw new IOException(Secret);
            _client.Writer.TryWrite(buffer.ToArray());
            if (gate != null) await gate.Task;
        }

        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
