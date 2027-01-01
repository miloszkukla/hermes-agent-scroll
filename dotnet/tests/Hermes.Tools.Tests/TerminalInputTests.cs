using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class TerminalInputTests : ToolFixture
{
    private static string Echo => OperatingSystem.IsWindows()
        ? "powershell.exe -NoProfile -NonInteractive -Command \"[Console]::OpenStandardInput().CopyTo([Console]::OpenStandardOutput())\""
        : "cat";

    private static async Task<string> Start(WorkspaceTools tools, string? command = null)
    {
        var job = await Run(tools, "terminal", new { command = command ?? Echo, background = true, interactive = true, timeout = 30 });
        Assert.True(job.GetProperty("stdin_open").GetBoolean());
        return job.GetProperty("session_id").GetString()!;
    }

    private static Task<JsonElement> Wait(WorkspaceTools tools, string id) =>
        Run(tools, "process_manage", new { action = "wait", session_id = id, timeout = 8 }).WaitAsync(TimeSpan.FromSeconds(10), Token);

    [Fact]
    public async Task RawTextSubmitAndEofReachExactlyOneInputPipe()
    {
        var approvals = new List<ApprovalRequest>();
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(true);
        });
        var id = await Start(tools);
        Assert.True(Assert.Single(tools.Activity().Processes).StdinOpen);
        Assert.Contains("Keep standard input open", Assert.Single(approvals).Details);
        var write = await Run(tools, "process_manage", new { action = "write", session_id = id, data = "Hé" });
        Assert.Equal("ok", write.GetProperty("status").GetString());
        Assert.Equal(3, write.GetProperty("bytes_written").GetInt32());
        var submit = await Run(tools, "process_manage", new { action = "submit", session_id = id, data = "llo" });
        Assert.Equal(4, submit.GetProperty("bytes_written").GetInt32());
        var blank = await Run(tools, "process_manage", new { action = "submit", session_id = id });
        Assert.Equal(1, blank.GetProperty("bytes_written").GetInt32());
        await Run(tools, "process_manage", new { action = "write", session_id = id, data = "last" });
        var close = await Run(tools, "process_manage", new { action = "close", session_id = id });
        Assert.Equal("stdin closed", close.GetProperty("message").GetString());
        Assert.False(Assert.Single(tools.Activity().Processes).StdinOpen);
        var result = await Wait(tools, id);
        Assert.Equal("exited", result.GetProperty("completion_reason").GetString());
        Assert.Equal(0, result.GetProperty("exit_code").GetInt32());
        Assert.Equal("Héllo\n\nlast", result.GetProperty("output").GetString());
        Assert.Equal(6, approvals.Count);
        Assert.All(approvals.Skip(1), request =>
        {
            Assert.Equal("process_manage", request.ToolName);
            Assert.Contains(id, request.Details);
            Assert.Contains("Never send secrets", request.Details);
        });
        Assert.Contains("\"Hé\"", approvals[2].Details);
        Assert.Contains("\"llo\\n\"", approvals[2].Details);
        Assert.Contains("\"last\"", approvals[^1].Details);
        Assert.Contains("end-of-file", approvals[^1].Details);
        var after = await Run(tools, "process_manage", new { action = "poll", session_id = id });
        Assert.False(after.GetProperty("stdin_open").GetBoolean());
        Assert.True((await Call(tools, "process_manage", new { action = "submit", session_id = id, data = "late" })).IsError);
        Assert.True((await Call(tools, "process_manage", new { action = "close", session_id = id })).IsError);
        Assert.Equal(6, approvals.Count);
    }

    [Fact]
    public async Task DecliningWritesAndCloseKeepsTheOriginalProcessOpenAndUnchanged()
    {
        var accept = false;
        var count = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            count++;
            return Task.FromResult(request.ToolName == "terminal" || accept);
        });
        var id = await Start(tools);
        foreach (var action in new[] { "write", "submit" })
        {
            var denied = await Call(tools, "process_manage", new { action, session_id = id, data = "private-text" });
            Assert.True(denied.IsError);
            Assert.DoesNotContain("private-text", denied.Content);
        }
        Assert.True((await Call(tools, "process_manage", new { action = "close", session_id = id })).IsError);
        Assert.True(Assert.Single(tools.Activity().Processes).StdinOpen);
        Assert.Equal(4, count);
        accept = true;
        await Run(tools, "process_manage", new { action = "submit", session_id = id, data = "first" });
        await Run(tools, "process_manage", new { action = "close", session_id = id });
        Assert.Equal("first\n", (await Wait(tools, id)).GetProperty("output").GetString());
        Assert.Equal(6, count);
    }

    [Fact]
    public async Task JobsWithoutOptInReceiveEofAndForegroundLaunchCannotOptIn()
    {
        var count = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            count++;
            return Task.FromResult(true);
        });
        var launch = await Run(tools, "terminal", new { command = Echo, background = true, timeout = 15 });
        var id = launch.GetProperty("session_id").GetString()!;
        Assert.False(launch.GetProperty("stdin_open").GetBoolean());
        Assert.True((await Call(tools, "process_manage", new { action = "write", session_id = id, data = "late" })).IsError);
        var exited = await Wait(tools, id);
        Assert.Equal("exited", exited.GetProperty("completion_reason").GetString());
        Assert.Empty(exited.GetProperty("output").GetString()!);
        Assert.True((await Call(tools, "terminal", new { command = Echo, interactive = true })).IsError);
        Assert.True((await Call(tools, "terminal", new { command = Echo, background = true, interactive = "true" })).IsError);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task AnotherChatCannotReadOrSupplyInputEvenWhenSharingTheSameDirectory()
    {
        var count = 0;
        await using var owner = new WorkspaceTools(Home, Workspace, Allow);
        await using var other = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            count++;
            return Task.FromResult(true);
        });
        var id = await Start(owner);
        foreach (var action in new[] { "write", "submit", "close" })
        {
            object args = action == "close" ? new { action, session_id = id } : new { action, session_id = id, data = "wrong" };
            var result = await Call(other, "process_manage", args);
            Assert.True(result.IsError);
            Assert.Contains("not_found", result.Content);
        }
        Assert.Empty(other.Activity().Processes);
        Assert.Equal(0, count);
        Assert.True(Assert.Single(owner.Activity().Processes).StdinOpen);
        await Run(owner, "process_manage", new { action = "close", session_id = id });
        Assert.Empty((await Wait(owner, id)).GetProperty("output").GetString()!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoteBackendsDoNotAdvertiseOrAcceptInput(bool docker)
    {
        var count = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            count++;
            return Task.FromResult(false);
        }, docker: docker ? new("example:fixture") : null, ssh: docker ? null : new("example.invalid", "fixture"));
        var launch = Assert.Single(tools.Definitions, t => t.Name == "terminal");
        var manage = Assert.Single(tools.Definitions, t => t.Name == "process_manage");
        Assert.DoesNotContain("interactive", launch.ParametersJson);
        Assert.DoesNotContain("submit", manage.ParametersJson);
        Assert.DoesNotContain("data", manage.ParametersJson);
        var result = await Call(tools, "terminal", new { command = Echo, background = true, interactive = true });
        Assert.True(result.IsError);
        Assert.Contains("local background", result.Content);
        Assert.True((await Call(tools, "process_manage", new { action = "submit", session_id = "fixture" })).IsError);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ByteLimitsCountNewlinesAndRejectInvalidInputBeforeApproval()
    {
        var approvals = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            approvals++;
            return Task.FromResult(true);
        });
        var id = await Start(tools);
        var full = new string('é', 8192);
        Assert.Equal(16384, Encoding.UTF8.GetByteCount(full));
        object[] invalid =
        [
            new { action = "write", session_id = id },
            new { action = "write", session_id = id, data = 5 },
            new { action = "submit", session_id = id, data = (string?)null },
            new { action = "close", session_id = id, data = "" },
            new { action = "poll", session_id = id, data = "unused" },
            new { action = "write", session_id = id, data = "value", offset = 1 },
            new { action = "write", session_id = id, data = "hidden\u001b[0m" },
            new { action = "write", session_id = id, data = "\u202ehidden" },
            new { action = "write", session_id = id, data = "before\rafter" },
            new { action = "write", session_id = id, data = full + "x" },
            new { action = "submit", session_id = id, data = full }
        ];
        foreach (var args in invalid) Assert.True((await Call(tools, "process_manage", args)).IsError);
        Assert.Equal(1, approvals);
        var write = await Run(tools, "process_manage", new { action = "write", session_id = id, data = full });
        Assert.Equal(16384, write.GetProperty("bytes_written").GetInt32());
        for (var index = 0; index < 15; index++)
            await Run(tools, "process_manage", new { action = "submit", session_id = id, data = new string('b', 16383) });
        var tooMuch = await Call(tools, "process_manage", new { action = "submit", session_id = id });
        Assert.True(tooMuch.IsError);
        Assert.Contains("256 KiB", tooMuch.Content);
        Assert.Equal(17, approvals);
        await Run(tools, "process_manage", new { action = "close", session_id = id });
        var exited = await Wait(tools, id);
        Assert.True(exited.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, exited.GetProperty("exit_code").GetInt32());
    }

    [Fact]
    public async Task ConcurrentInputsCannotInterleaveWithAnUnfinishedApproval()
    {
        var reviewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            if (request.ToolName == "terminal") return Task.FromResult(true);
            count++;
            reviewing.TrySetResult();
            return release.Task;
        });
        var id = await Start(tools);
        var first = Call(tools, "process_manage", new { action = "write", session_id = id, data = "first" });
        await reviewing.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var interleaved = await Call(tools, "process_manage", new { action = "submit", session_id = id, data = "interleaved" });
        Assert.True(interleaved.IsError);
        Assert.Contains("pending", interleaved.Content);
        Assert.True((await Call(tools, "process_manage", new { action = "close", session_id = id })).IsError);
        Assert.Equal(1, count);
        release.SetResult(true);
        Assert.False((await first).IsError);
        await Run(tools, "process_manage", new { action = "close", session_id = id });
        Assert.Equal("first", (await Wait(tools, id)).GetProperty("output").GetString());
    }

    [Fact]
    public async Task CancellingBeforeApprovalLeavesTheJobAvailableForAnotherInput()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var reviewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            if (request.ToolName == "terminal") return Task.FromResult(true);
            reviewing.TrySetResult();
            return release.Task;
        });
        var id = await Start(tools);
        var args = JsonSerializer.Serialize(new { action = "submit", session_id = id, data = "cancelled" });
        var transfer = tools.ExecuteAsync(new ToolCall("cancel", "process_manage", args), stop.Token);
        await reviewing.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.WaitAsync(TimeSpan.FromSeconds(5), Token));
        release.SetResult(true);
        await Run(tools, "process_manage", new { action = "submit", session_id = id, data = "accepted" });
        await Run(tools, "process_manage", new { action = "close", session_id = id });
        Assert.Equal("accepted\n", (await Wait(tools, id)).GetProperty("output").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingOrDisposingTheChatInterruptsInputWaitingForApproval(bool dispose)
    {
        var reviewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            if (request.ToolName == "terminal") return Task.FromResult(true);
            reviewing.SetResult();
            return release.Task;
        });
        var id = await Start(tools);
        using var child = Process.GetProcessById(Assert.Single(tools.Activity().Processes).Pid);
        var pending = Call(tools, "process_manage", new { action = "submit", session_id = id, data = "late" });
        await reviewing.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var close = dispose ? tools.DisposeAsync().AsTask() : tools.StopProcessAsync(id, Token);
        await close.WaitAsync(TimeSpan.FromSeconds(8), Token);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(result.IsError);
        Assert.Contains("closed", result.Content);
        Assert.True(child.HasExited);
        release.SetResult(true);
        if (!dispose) Assert.False(Assert.Single(tools.Activity().Processes).StdinOpen);
    }

    [Fact]
    public async Task CloseLetsACommandFinishProcessingAfterEofWithoutExposingArgumentsInListings()
    {
        if (OperatingSystem.IsWindows()) return;
        const string command = "cat >/dev/null && printf 'after EOF'";
        ApprovalRequest? last = null;
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            last = request;
            return Task.FromResult(true);
        });
        var id = await Start(tools, command);
        var before = await Run(tools, "process_manage", new { action = "list" });
        Assert.DoesNotContain("after EOF", before.GetRawText());
        await Run(tools, "process_manage", new { action = "write", session_id = id, data = "incomplete" });
        await Run(tools, "process_manage", new { action = "close", session_id = id });
        Assert.Contains(command, last!.Details);
        Assert.Contains("incomplete", last.Details);
        var exited = await Wait(tools, id);
        Assert.Equal("after EOF", exited.GetProperty("output").GetString());
        Assert.Equal(0, exited.GetProperty("exit_code").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABlockedWriteStopsANonReadingJobOnTimeoutOrCancellation(bool cancel)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            if (cancel && request.ToolName == "process_manage") stop.CancelAfter(TimeSpan.FromSeconds(1));
            return Task.FromResult(true);
        });
        var id = await Start(tools, "sleep 30");
        using var child = Process.GetProcessById(Assert.Single(tools.Activity().Processes).Pid);
        ToolResult? blocked = null;
        var args = JsonSerializer.Serialize(new { action = "write", session_id = id, data = new string('b', 16384) });
        for (var index = 0; index < 16; index++)
        {
            try
            {
                var result = await tools.ExecuteAsync(new ToolCall("blocked", "process_manage", args), stop.Token)
                    .WaitAsync(TimeSpan.FromSeconds(12), Token);
                if (!result.IsError) continue;
                blocked = result;
            }
            catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
            break;
        }
        if (cancel)
        {
            Assert.True(stop.IsCancellationRequested);
            Assert.Null(blocked);
        }
        else
        {
            Assert.NotNull(blocked);
            Assert.Contains("timed out", blocked.Content);
        }
        Assert.Equal("killed", (await Wait(tools, id)).GetProperty("completion_reason").GetString());
        Assert.True(child.HasExited);
    }
}
