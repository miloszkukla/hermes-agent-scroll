using System.Text;
using System.Text.Json;

namespace Hermes.Codex.Tests;

public sealed partial class WireTests
{
    [Theory]
    [InlineData("item/commandExecution/requestApproval", """{"decision":"decline"}""")]
    [InlineData("item/fileChange/requestApproval", """{"decision":"decline"}""")]
    [InlineData("applyPatchApproval", """{"decision":"denied"}""")]
    [InlineData("execCommandApproval", """{"decision":"denied"}""")]
    [InlineData("item/permissions/requestApproval", """{"permissions":{},"scope":"turn"}""")]
    [InlineData("item/tool/requestUserInput", """{"answers":{}}""")]
    [InlineData("item/tool/call", """{"success":false,"contentItems":[]}""")]
    [InlineData("mcpServer/elicitation/request", """{"action":"decline"}""")]
    [InlineData("account/chatgptAuthTokens/refresh", """{"code":-32000,"message":"Request declined."}""")]
    [InlineData("attestation/generate", """{"code":-32000,"message":"Request declined."}""")]
    [InlineData("unrecognized/operation", """{"code":-32601,"message":"Request declined."}""")]
    public async Task Server_request_with_same_numeric_id_is_denied_then_the_session_fails_closed(string method, string expected)
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        var next = wire.ReadAsync(CancellationToken.None);
        var call = wire.CallAsync("turn/start", new { }, CancellationToken.None);
        var id = (await pipe.NextAsync()).GetProperty("id");
        pipe.Send(new
        {
            id, method,
            @params = new
            {
                threadId = "fixture", turnId = "turn", itemId = "item", callId = "call", startedAtMs = 42,
                command = new[] { Secret }, fileChanges = new { }, parsedCmd = Array.Empty<string>(), cwd = "/work",
                tool = Secret, arguments = new { }, conversationId = "example", permissions = new { network = new { enabled = true } },
                reason = "unauthorized", isBlocking = true, questions = Array.Empty<string>(), serverName = "example",
                mode = "form", requestedSchema = new { }, message = Secret
            }
        });
        pipe.Send(new { id, result = new { untrusted = Secret } });
        var refusal = await pipe.NextAsync();
        Assert.Equal(id.GetInt64(), refusal.GetProperty("id").GetInt64());
        Assert.DoesNotContain(Secret, refusal.GetRawText());
        Assert.Equal(2, refusal.EnumerateObject().Count());
        string property = expected.Contains("code", StringComparison.Ordinal) ? "error" : "result";
        Assert.Equal(expected, refusal.GetProperty(property).GetRawText());
        await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await ClosedAsync(call);
        await ClosedAsync(next);
        Assert.Throws<InvalidOperationException>(() => wire.TryRead(out _));
        Assert.False(pipe.HasWrites);
    }

    [Fact]
    public async Task Stalled_denial_fences_existing_notices_and_dispatch_before_owner_teardown()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        pipe.BlockWriter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            pipe.Send(new { method = "turn/completed", @params = new { turn = new { id = "turn" } } });
            pipe.Send(new { id = "server-2", method = "item/tool/call", @params = new { }, emittedAtMs = 42 });
            var denial = await pipe.NextAsync();
            Assert.Equal("server-2", denial.GetProperty("id").GetString());
            Assert.False(denial.GetProperty("result").GetProperty("success").GetBoolean());
            Assert.Throws<InvalidOperationException>(() => wire.TryRead(out _));
            await ClosedAsync(wire.CallAsync("turn/start", new { }, CancellationToken.None));
            await wire.DisposeAsync().AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
            await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.False(pipe.HasWrites);
        }
        finally { pipe.BlockWriter.TrySetResult(); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"id":2,"result":{"state":true,"state":true}}""")]
    [InlineData("""{"id":2,"result":[1]}""")]
    [InlineData("""{"id":2,"result":{},"error":{"message":"synthetic-private-diagnostic","code":0}}""")]
    [InlineData("""{"id":2,"error":{"message":"synthetic-private-diagnostic","code":-32602}}""")]
    [InlineData("""{"id":2,"result":{"nested":[{"a":1,"\u0061":2}]}}""")]
    [InlineData("""{"id":2,"id":2,"result":{}}""")]
    [InlineData("""{"id":"2","result":{}}""")]
    [InlineData("""{"id":3,"result":{}}""")]
    [InlineData("""{"id":2.0,"result":{}}""")]
    [InlineData("""{"id":2,"result":{},"method":"warning"}""")]
    [InlineData("""{"id":2,"result":{},"extra":false}""")]
    [InlineData("""{"id":2,"result":{"ignored":"\uD800"}}""")]
    [InlineData("""{"method":"unknown","params":{}}""")]
    [InlineData("""{"method":"warning","params":null}""")]
    [InlineData("""{"method":"warning","params":{"message":"fiction"},"emittedAtMs":-1}""")]
    [InlineData("""{"method":"warning","params":{},"emittedAtMs":"42"}""")]
    [InlineData("""{"method":"warning","params":{},"result":{}}""")]
    [InlineData("""{"id":null,"method":"item/tool/call","params":{}}""")]
    [InlineData("""{"id":"server","method":"item/tool/call","params":{},"result":{}}""")]
    [InlineData("""{"id":"server","method":"item/tool/call","params":{},"trace":{"bad":1}}""")]
    public async Task Broken_or_ambiguous_envelopes_fail_both_readers_without_detail(string line)
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        var call = wire.CallAsync("turn/start", new { }, CancellationToken.None);
        await pipe.NextAsync();
        var next = wire.ReadAsync(CancellationToken.None);
        pipe.SendBytes(Encoding.UTF8.GetBytes(line + "\n"));
        await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await ClosedAsync(call);
        await ClosedAsync(next);
        Assert.False(pipe.HasWrites);
    }

    [Theory]
    [InlineData("eof")]
    [InlineData("partial")]
    [InlineData("invalid-utf8")]
    [InlineData("depth")]
    [InlineData("nodes")]
    [InlineData("huge")]
    [InlineData("notice-count")]
    [InlineData("notice-bytes")]
    public async Task Broken_stream_or_exhausted_budget_retires_the_wire(string fault)
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        switch (fault)
        {
            case "eof":
                pipe.Eof();
                break;
            case "partial":
                pipe.SendBytes("""{"method":"warning","params":{"message":"synthetic-private-diagnostic"}}"""u8.ToArray());
                pipe.Eof();
                break;
            case "invalid-utf8":
                pipe.SendBytes([.. "{\"method\":\"warning\",\"params\":{\"message\":\""u8, 0xff, .. "\"}}\n"u8]);
                break;
            case "depth":
                pipe.SendBytes(Encoding.UTF8.GetBytes("{\"method\":\"warning\",\"params\":{\"nested\":" +
                    new string('[', 64) + new string(']', 64) + "}}\n"));
                break;
            case "nodes":
                pipe.Send(new { method = "warning", @params = new { nested = new int[65536] } });
                break;
            case "huge":
                pipe.SendBytes(new byte[2 * 1024 * 1024 + 1], 8192);
                break;
            case "notice-count":
                for (int i = 0; i <= 1024; i++) pipe.Send(new { method = "warning", @params = new { message = Secret } });
                break;
            case "notice-bytes":
                string large = new('x', 1024 * 1024);
                for (int i = 0; i < 8; i++) pipe.Send(new { method = "warning", @params = new { message = large } });
                break;
        }
        await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(() => wire.TryRead(out _));
        await ClosedAsync(wire.ReadAsync(CancellationToken.None));
        Assert.False(pipe.HasWrites);
    }

    [Fact]
    public async Task Exact_frame_budget_is_accepted_but_oversize_local_frame_is_never_written()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        const int max = 2 * 1024 * 1024;
        string prefix = "{\"method\":\"warning\",\"params\":{\"message\":\"";
        string suffix = "\"}}";
        string large = new('x', max - prefix.Length - suffix.Length);
        pipe.SendBytes(Encoding.UTF8.GetBytes(prefix + large + suffix + "\n"), 8191);
        Assert.Equal(large.Length, (await wire.ReadAsync(CancellationToken.None).WaitAsync(Limit, TestContext.Current.CancellationToken))
            .Params.GetProperty("message").GetString()!.Length);
        await ClosedAsync(wire.CallAsync("turn/start", new { input = new string('x', max) }, CancellationToken.None));
        Assert.False(pipe.HasWrites);
    }

    [Fact]
    public async Task Writer_exception_cannot_leak_pipe_details()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        pipe.ThrowOnWrite = true;
        await ClosedAsync(wire.CallAsync("turn/start", new { }, CancellationToken.None));
        await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Cancellation_while_handshake_is_pending_unblocks_immediately()
    {
        using var pipe = new Pipe();
        using var cancelled = new CancellationTokenSource();
        var connect = CodexWire.ConnectAsync(pipe, pipe, cancelled.Token);
        await pipe.NextAsync();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Limit, TestContext.Current.CancellationToken));
        Assert.False(pipe.HasWrites);
    }

    [Fact]
    public async Task Disposal_unblocks_pending_operations_even_when_destination_ignores_cancellation()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        pipe.BlockWriter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var next = wire.ReadAsync(CancellationToken.None);
            var first = wire.CallAsync("turn/start", new { }, CancellationToken.None);
            await pipe.NextAsync();
            var second = wire.CallAsync("turn/interrupt", new { }, CancellationToken.None);
            await wire.DisposeAsync().AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
            await wire.DisposeAsync().AsTask().WaitAsync(Limit, TestContext.Current.CancellationToken);
            await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await ClosedAsync(next);
            await ClosedAsync(first);
            await ClosedAsync(second);
            Assert.False(pipe.HasWrites);
        }
        finally { pipe.BlockWriter.TrySetResult(); }
    }

    [Fact]
    public async Task Caller_cancellation_during_a_stalled_write_fails_closed_instead_of_retrying()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        using var cancel = new CancellationTokenSource();
        pipe.BlockWriter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var call = wire.CallAsync("turn/start", new { }, cancel.Token);
            await pipe.NextAsync();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                call.WaitAsync(Limit, TestContext.Current.CancellationToken));
            await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await ClosedAsync(wire.CallAsync("turn/interrupt", new { }, CancellationToken.None));
            Assert.False(pipe.HasWrites);
        }
        finally { pipe.BlockWriter.TrySetResult(); }
    }

    [Fact]
    public async Task A_forged_reply_for_a_waiting_unwritten_interrupt_is_fatal()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        pipe.BlockWriter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var first = wire.CallAsync("turn/start", new { }, CancellationToken.None);
            await pipe.NextAsync();
            var waiting = wire.CallAsync("turn/interrupt", new { }, CancellationToken.None);
            pipe.Send(new { id = 3, result = new { interrupted = true } });
            await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await ClosedAsync(first);
            await ClosedAsync(waiting);
            Assert.False(pipe.HasWrites);
        }
        finally { pipe.BlockWriter.TrySetResult(); }
    }

    [Fact]
    public async Task Previously_queued_interrupt_cannot_suppress_a_server_request_denial()
    {
        using var pipe = new Pipe();
        await using var wire = await pipe.ConnectAsync();
        pipe.BlockWriter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var first = wire.CallAsync("turn/start", new { }, CancellationToken.None);
            await pipe.NextAsync();
            var waiting = wire.CallAsync("turn/interrupt", new { }, CancellationToken.None);
            pipe.Send(new { id = "server", method = "item/fileChange/requestApproval", @params = new { } });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(Limit);
            while (true)
            {
                try { wire.TryRead(out _); }
                catch (InvalidOperationException) { break; }
                await Task.Delay(1, timeout.Token);
            }
            pipe.BlockWriter.TrySetResult();
            await wire.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
            await ClosedAsync(first);
            await ClosedAsync(waiting);
            Assert.True(pipe.HasWrites);
            var refusal = await pipe.NextAsync();
            Assert.Equal("server", refusal.GetProperty("id").GetString());
            Assert.Equal("decline", refusal.GetProperty("result").GetProperty("decision").GetString());
            Assert.False(pipe.HasWrites);
        }
        finally { pipe.BlockWriter.TrySetResult(); }
    }
}
