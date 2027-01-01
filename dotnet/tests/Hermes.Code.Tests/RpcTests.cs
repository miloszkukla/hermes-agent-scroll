using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Code.Tests;

public sealed class RpcTests : CodeFixture
{
    private static byte[] Frame(string name = "read_file") =>
        JsonSerializer.SerializeToUtf8Bytes(new { tool = name, args = new { path = "fixture.md" } });

    [Theory]
    [InlineData("""{"tool":"memory","args":{"action":"list"}}""")]
    [InlineData("""{"tool":"execute_code","args":{"code":"print(1)"}}""")]
    [InlineData("""{"tool":"process_manage","args":{"action":"list"}}""")]
    [InlineData("""{"tool":"web_extract","args":{"urls":[]}}""")]
    [InlineData("""{"tool":"terminal","args":{"command":"echo test","background":true}}""")]
    [InlineData("""{"tool":"terminal","args":{"command":"echo test","pty":true}}""")]
    [InlineData("""{"tool":"terminal","args":{"command":"echo test","host":"other"}}""")]
    [InlineData("""{"tool":"write_file","args":{"path":"a","content":"b","cross_profile":true}}""")]
    [InlineData("""{"tool":"read_file","args":{"path":"one","path":"two"}}""")]
    [InlineData("""{"tool":"read_file","args":null}""")]
    [InlineData("""{"tool":"read_file","args":{},"id":"injected"}""")]
    [InlineData("[]")]
    [InlineData("malformed")]
    public async Task HostValidatesTheAllowlistGrantAndParametersIndependentlyOfPython(string raw)
    {
        var calls = 0;
        var rpc = new CodeRpc(["read_file", "terminal", "write_file", "process_manage", "execute_code", "memory"], 10, (_, _) =>
        {
            calls++;
            return Task.FromResult(new ToolResult("{}"));
        }, []);
        var result = await rpc.HandleAsync(Encoding.UTF8.GetBytes(raw), Token);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(result).TryGetProperty("error", out _));
        Assert.Equal(0, calls);
        Assert.Empty(rpc.Calls);
    }

    [Fact]
    public async Task CallbackDenialsAndExceptionsCountTowardTheBudgetWithoutExposingExceptionText()
    {
        var calls = 0;
        var rpc = new CodeRpc(["read_file"], 2, (_, _) =>
        {
            calls++;
            if (calls == 1) return Task.FromResult(new ToolResult("Rejected.", true));
            throw new InvalidOperationException("private exception text");
        }, []);
        var first = JsonSerializer.Deserialize<JsonElement>(await rpc.HandleAsync(Frame(), Token));
        Assert.Equal("Rejected.", first.GetProperty("error").GetString());
        var second = Encoding.UTF8.GetString(await rpc.HandleAsync(Frame(), Token));
        Assert.DoesNotContain("private exception text", second);
        Assert.Contains("tool failed", second);
        var over = Encoding.UTF8.GetString(await rpc.HandleAsync(Frame(), Token));
        Assert.Contains("limit reached", over);
        Assert.Equal(2, calls);
        Assert.Equal(["read_file", "read_file"], rpc.Calls);
        Assert.Equal(3, rpc.Errors.Count);
    }

    [Fact]
    public async Task FrameLengthRequestAttemptsAndReturnedDataHaveIndependentBounds()
    {
        var calls = 0;
        var rpc = new CodeRpc(["read_file"], 1, (_, _) =>
        {
            calls++;
            return Task.FromResult(new ToolResult(new string('v', CodeRpc.MaxReplyBytes + 1)));
        }, []);
        await Assert.ThrowsAsync<CodeFailure>(() => rpc.HandleAsync(new byte[CodeRpc.MaxRequestBytes + 1], Token));
        Assert.Equal(0, calls);
        Assert.Contains("too large", Encoding.UTF8.GetString(await rpc.HandleAsync(Frame(), Token)));
        Assert.Equal(1, calls);
        for (var index = 0; index < 8; index++)
            Assert.Contains("limit reached", Encoding.UTF8.GetString(await rpc.HandleAsync(Frame(), Token)));
        await Assert.ThrowsAsync<CodeFailure>(() => rpc.HandleAsync(Frame(), Token));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("synthetic-secret-value")]
    [InlineData("synthetic+secret<value>")]
    [InlineData("quoted\"text\nwith 🐎")]
    public async Task RedactionAndAttachmentRestrictionsApplyBeforeReturningDataToPython(string privateText)
    {
        var rpc = new CodeRpc(["read_file"], 4, (call, _) =>
        {
            Assert.StartsWith("code_", call.Id);
            return Task.FromResult(new ToolResult(JsonSerializer.Serialize(new { content = privateText })));
        }, [privateText]);
        var response = await rpc.HandleAsync(Frame(), Token);
        Assert.Equal("***", JsonSerializer.Deserialize<JsonElement>(response).GetProperty("content").GetString());
        var attachment = new CodeRpc(["read_file"], 1, (_, _) =>
            Task.FromResult(new ToolResult("{}", Attachments: [new("example", "text/plain", "ZGF0YQ==")])), []);
        var refused = Encoding.UTF8.GetString(await attachment.HandleAsync(Frame(), Token));
        Assert.Contains("attachment", refused);
        Assert.DoesNotContain("ZGF0YQ", refused);
    }

    [Fact]
    public async Task TextReplyBudgetAlsoAppliesAcrossMultipleCallbacks()
    {
        var response = JsonSerializer.Serialize(new { content = new string('a', 500_000) });
        var rpc = new CodeRpc(["read_file"], 20, (_, _) => Task.FromResult(new ToolResult(response)), []);
        for (var index = 0; index < 8; index++)
            Assert.Equal(response.Length, (await rpc.HandleAsync(Frame(), Token)).Length);
        var over = Encoding.UTF8.GetString(await rpc.HandleAsync(Frame(), Token));
        Assert.Contains("output budget", over);
        Assert.Contains("exhausted", Encoding.UTF8.GetString(await rpc.HandleAsync(Frame(), Token)));
        Assert.Equal(9, rpc.Calls.Count);
    }
}
