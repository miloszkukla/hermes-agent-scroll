using System.Diagnostics;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class BackgroundTerminalTests : ToolFixture
{
    private static string Sleep => OperatingSystem.IsWindows()
        ? "powershell.exe -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 30\""
        : "sleep 30";

    private static async Task<(string Id, int Pid)> Start(WorkspaceTools tools, string command, int timeout = 30)
    {
        var result = await Run(tools, "terminal", new { command, background = true, timeout });
        return (result.GetProperty("session_id").GetString()!, result.GetProperty("pid").GetInt32());
    }

    private static Task<JsonElement> Manage(WorkspaceTools tools, string id, string action, int timeout = 5) =>
        Run(tools, "process_manage", new { action, session_id = id, timeout }).WaitAsync(TimeSpan.FromSeconds(10), Token);

    [Fact]
    public async Task BackgroundLaunchRequiresApprovalAndProcessIdsArePrivateToTheChat()
    {
        var approvals = new List<ApprovalRequest>();
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(true);
        });
        await using var other = new WorkspaceTools(Home, Workspace, Allow);
        await using var readOnly = new WorkspaceTools(Home, Workspace);
        Assert.DoesNotContain(readOnly.Definitions, d => d.Name == "process_manage");
        Assert.True((await Call(readOnly, "process_manage", new { action = "list" })).IsError);

        var (id, pid) = await Start(tools, Sleep);
        using var child = Process.GetProcessById(pid);
        var approval = Assert.Single(approvals);
        Assert.Contains("background", approval.Description);
        Assert.Contains(Sleep, approval.Details);
        Assert.Contains("30 seconds", approval.Details);
        Assert.Contains("after this turn", approval.Details);

        var list = await Run(tools, "process_manage", new { action = "list" });
        var item = Assert.Single(list.GetProperty("processes").EnumerateArray());
        Assert.Equal(id, item.GetProperty("session_id").GetString());
        Assert.Equal("running", item.GetProperty("status").GetString());
        var empty = await Run(other, "process_manage", new { action = "list" });
        Assert.Empty(empty.GetProperty("processes").EnumerateArray());
        foreach (var action in new[] { "poll", "log", "kill", "wait" })
        {
            var result = await Call(other, "process_manage", new { action, session_id = id });
            Assert.True(result.IsError);
            Assert.Contains("not_found", result.Content);
        }
        Assert.True((await Call(tools, "process_manage", new { action = "kill", session_id = pid.ToString() })).IsError);
        Assert.False(child.HasExited);
        var stopped = await Manage(tools, id, "kill");
        Assert.Equal("killed", stopped.GetProperty("status").GetString());
        Assert.True(child.HasExited);
        Assert.Single(approvals);
    }

    [Fact]
    public async Task LogHasStableZeroBasedPagesAndASeparateTail()
    {
        Seed("sub/input.md", "one\ntwo\nthree\nfour\n");
        var command = OperatingSystem.IsWindows() ? "type input.md" : "cat input.md";
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var launch = await Run(tools, "terminal", new { command, background = true, workdir = "sub", timeout = 15 });
        var id = launch.GetProperty("session_id").GetString()!;
        var result = await Manage(tools, id, "wait");
        Assert.Equal(0, result.GetProperty("exit_code").GetInt32());
        var first = await Run(tools, "process_manage", new { action = "log", session_id = id, offset = 0, limit = 2 });
        Assert.Equal("one\ntwo", first.GetProperty("output").GetString());
        Assert.Equal(2, first.GetProperty("next_offset").GetInt32());
        Assert.Equal(4, first.GetProperty("total_lines").GetInt32());
        var last = await Run(tools, "process_manage", new { action = "log", session_id = id, limit = 2 });
        Assert.Equal("three\nfour", last.GetProperty("output").GetString());
        Assert.Equal(2, last.GetProperty("offset").GetInt32());
        var poll = await Manage(tools, id, "poll");
        Assert.Equal("exited", poll.GetProperty("status").GetString());
        Assert.Contains("four", poll.GetProperty("output_preview").GetString());
        Assert.True((await Call(tools, "process_manage", new { action = "write", session_id = id, data = "unsupported" })).IsError);
    }

    [Fact]
    public async Task WaitTimeoutLeavesTheCommandRunningAndLaunchTimeoutStopsIt()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var (id, _) = await Start(tools, Sleep);
        var (shortId, shortPid) = await Start(tools, Sleep, timeout: 2);
        using var shortProcess = Process.GetProcessById(shortPid);
        var waiting = await Manage(tools, id, "wait", timeout: 1);
        Assert.Equal("timeout", waiting.GetProperty("status").GetString());
        Assert.True(waiting.GetProperty("process_running").GetBoolean());
        var expired = await Manage(tools, shortId, "wait");
        Assert.True(expired.GetProperty("timed_out").GetBoolean());
        Assert.Equal("timeout", expired.GetProperty("completion_reason").GetString());
        Assert.True(shortProcess.HasExited);
        Assert.Equal("running", (await Manage(tools, id, "poll")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task CancellingTheLaunchingTurnStopsOnlyItsOwnJob()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var command = JsonSerializer.Serialize(new { command = Sleep, background = true });
        var first = await tools.ExecuteAsync(new ToolCall("start", "terminal", command), cts.Token);
        Assert.False(first.IsError, first.Content);
        var entry = JsonSerializer.Deserialize<JsonElement>(first.Content);
        var firstId = entry.GetProperty("session_id").GetString()!;
        using var child = Process.GetProcessById(entry.GetProperty("pid").GetInt32());
        var (secondId, _) = await Start(tools, Sleep);
        cts.Cancel();
        var stopped = await Manage(tools, firstId, "wait");
        Assert.Equal("cancelled", stopped.GetProperty("completion_reason").GetString());
        Assert.True(child.HasExited);
        Assert.Equal("running", (await Manage(tools, secondId, "poll")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ShutdownIsIdempotentAndClosesAnEntireConversation()
    {
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        try
        {
            var jobs = new List<(string Id, int Pid)>();
            for (var i = 0; i < 4; i++)
                jobs.Add(await Start(tools, Sleep));
            var extra = await Call(tools, "terminal", new { command = "echo too-many > overflow.md", background = true });
            Assert.True(extra.IsError);
            Assert.False(File.Exists(Path.Join(Workspace, "overflow.md")));
            using var child = Process.GetProcessById(jobs[0].Pid);
            using var other = Process.GetProcessById(jobs[3].Pid);
            await tools.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(child.HasExited);
            Assert.True(other.HasExited);
            Assert.True((await Call(tools, "terminal", new { command = "echo closed > overflow.md", background = true })).IsError);
            Assert.False(File.Exists(Path.Join(Workspace, "overflow.md")));
        }
        finally
        {
            tools.Dispose();
        }
    }

    [Fact]
    public async Task ClosingAChatBeforeApprovalReturnsPreventsLateLaunch()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            entered.SetResult();
            return complete.Task;
        });
        var pending = Call(tools, "terminal", new { command = "echo late > late.md", background = true });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await tools.DisposeAsync();
        complete.SetResult(true);
        Assert.True((await pending).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "late.md")));
    }

    [Fact]
    public async Task ShutdownStopsTheShellAndItsChildBeforeTheyCanWrite()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/setsid")) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        const string command = "(sleep 2; echo late > delayed.md) & echo ready > spawned.md; wait";
        var (_, pid) = await Start(tools, command);
        using var shell = Process.GetProcessById(pid);
        var spawned = Path.Join(Workspace, "spawned.md");
        for (var i = 0; i < 100 && !File.Exists(spawned); i++)
            await Task.Delay(20, Token);
        Assert.True(File.Exists(spawned));
        tools.Dispose();
        Assert.True(shell.HasExited);
        await Task.Delay(TimeSpan.FromMilliseconds(2200), Token);
        Assert.False(File.Exists(Path.Join(Workspace, "delayed.md")));
    }

    [Fact]
    public async Task CompletedHistoryIsBoundedAndOldJobsCannotBeManaged()
    {
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var ids = new List<string>();
        for (var i = 0; i < 9; i++)
        {
            var (id, _) = await Start(tools, "echo done");
            ids.Add(id);
            await Manage(tools, id, "wait");
        }
        var list = await Run(tools, "process_manage", new { action = "list" });
        Assert.Equal(ids.Skip(1), list.GetProperty("processes").EnumerateArray().Select(p => p.GetProperty("session_id").GetString()));
        Assert.True((await Call(tools, "process_manage", new { action = "log", session_id = ids[0] })).IsError);
    }

    [Fact]
    public async Task RollingCaptureRetainsTheEndOfBothStreamsAndRedactsBeforePaging()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        const string command = """
            head -c 80000 /dev/zero | tr '\000' x
            printf '\npassword=sample-secret-value\nlast-out\n'
            head -c 80000 /dev/zero | tr '\000' y >&2
            printf '\nlast-error\n' >&2
            exit 13
            """;
        var (id, _) = await Start(tools, command);
        var result = await Manage(tools, id, "wait");
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(13, result.GetProperty("exit_code").GetInt32());
        var output = result.GetProperty("output").GetString()!;
        Assert.InRange(output.Length, 90_000, 100_001);
        Assert.Contains("last-out", output);
        Assert.Contains("last-error", output);
        Assert.DoesNotContain("sample-secret-value", output);
        var log = await Manage(tools, id, "log");
        Assert.DoesNotContain("sample-secret-value", log.GetRawText());
        Assert.Contains("last-error", log.GetProperty("output").GetString());
        var list = await Run(tools, "process_manage", new { action = "list" });
        Assert.DoesNotContain("sample-secret-value", list.GetRawText());
    }
}
