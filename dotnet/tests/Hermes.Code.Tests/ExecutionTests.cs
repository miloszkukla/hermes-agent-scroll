using System.Diagnostics;
using System.Text.Json;
using Hermes.Tools;

namespace Hermes.Code.Tests;

public sealed class ExecutionTests : CodeFixture
{
    private const string NeedsPython = "Set HERMES_TEST_PYTHON to a trusted Python 3 interpreter to enable this test.";

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task IsolatedInterpreterRunsOnceInACleanTemporaryDirectory()
    {
        const string source = """
            import json, os, sys
            import hermes_tools
            from pathlib import Path
            Path("temporary.md").write_text("only this run")
            print(json.dumps({
                "value": sum([2, 3, 5]), "cwd": os.getcwd(), "home": os.environ["HOME"],
                "flags": [sys.flags.isolated, sys.flags.no_site, sys.flags.utf8_mode, sys.dont_write_bytecode],
                "input": sys.stdin.read(), "callbacks": hermes_tools.__all__, "env": sorted(os.environ)
            }))
            """;
        var approvals = 0;
        var response = await Run(source, approval: (request, _) =>
        {
            approvals++;
            Assert.Equal("execute_code", request.ToolName);
            Assert.Contains("under your account", request.Details);
            Assert.Contains("network", request.Details);
            Assert.Contains("temporary folder", request.Details);
            Assert.Contains("15 seconds, 50 callbacks", request.Details);
            Assert.Contains(Project, request.Details);
            Assert.EndsWith(source, request.Details);
            return Task.FromResult(true);
        });
        Assert.Equal(1, approvals);
        var result = Result(response);
        Assert.Equal("success", result.GetProperty("status").GetString());
        Assert.Equal(0, result.GetProperty("exit_code").GetInt32());
        Assert.Equal(0, result.GetProperty("tool_calls_made").GetInt32());
        Assert.Empty(result.GetProperty("stderr").GetString()!);
        var payload = JsonSerializer.Deserialize<JsonElement>(result.GetProperty("output").GetString()!);
        Assert.Equal(10, payload.GetProperty("value").GetInt32());
        Assert.Equal("[1, 1, 1, true]", payload.GetProperty("flags").GetRawText());
        Assert.Equal("", payload.GetProperty("input").GetString());
        Assert.Equal(["json_parse", "shell_quote", "retry"], payload.GetProperty("callbacks").EnumerateArray().Select(e => e.GetString()));
        Assert.All(payload.GetProperty("env").EnumerateArray(), entry =>
            Assert.Contains(entry.GetString(), new[] { "HOME", "USERPROFILE", "TMP", "TEMP", "TMPDIR", "PATH", "LANG", "SYSTEMROOT", "SystemRoot" }));
        var cwd = payload.GetProperty("cwd").GetString();
        Assert.Equal(payload.GetProperty("home").GetString(), cwd);
        Assert.NotEqual(Project, cwd);
        Assert.False(Directory.Exists(cwd));
        Assert.False(Directory.Exists(Home));
        Assert.Empty(Directory.GetFileSystemEntries(Project));
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task NoStateSurvivesBetweenCallsAndCodeDoesNotNeedShellEscaping()
    {
        var first = Result(await Run("message = \"Apostrophe ' and quoted \\\"text\\\" — 你好\"\nprint(message)"));
        Assert.Equal("Apostrophe ' and quoted \"text\" — 你好", first.GetProperty("output").GetString()!.TrimEnd());
        var second = Result(await Run("print('message' in globals())"));
        Assert.Equal("False", second.GetProperty("output").GetString()!.TrimEnd());
        var error = await Run("raise RuntimeError('fixture exception')");
        Assert.True(error.IsError);
        var payload = JsonSerializer.Deserialize<JsonElement>(error.Content);
        Assert.Equal("error", payload.GetProperty("status").GetString());
        Assert.Contains("fixture exception", payload.GetProperty("stderr").GetString());
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task CallbacksUseExistingReadReceiptsApprovalsAndCheckpoints()
    {
        var path = Path.Join(Project, "sample.md");
        await File.WriteAllTextAsync(path, "initial", Token);
        var approvals = new List<string>();
        Hermes.Core.ApprovalHandler approve = (request, _) =>
        {
            approvals.Add(request.ToolName);
            return Task.FromResult(true);
        };
        await using var tools = new WorkspaceTools(Home, Project, approve);
        const string code = """
            from hermes_tools import read_file, write_file, patch, search_files
            print(read_file("sample.md")["content"].strip())
            print(write_file("sample.md", "updated")["verified"])
            print(patch("sample.md", "updated", "revised")["success"])
            print(search_files("revised")["matches"][0]["path"])
            """;
        var result = Result(await Run(code, approval: approve, enabled: tools.Definitions, dispatch: tools.ExecuteAsync));
        Assert.Equal("1|initial\nTrue\nTrue\nsample.md\n", result.GetProperty("output").GetString()!.ReplaceLineEndings("\n"));
        Assert.Equal(4, result.GetProperty("tool_calls_made").GetInt32());
        Assert.Equal(["execute_code", "write_file", "patch"], approvals);
        Assert.Equal("revised", await File.ReadAllTextAsync(path, Token));
        Assert.Equal(2, tools.Checkpoints.Count);
        Assert.False((await tools.UndoAsync(Allow, Token)).IsError);
        Assert.Equal("updated", await File.ReadAllTextAsync(path, Token));
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task ApprovingPythonDoesNotApproveItsFileOrShellRequests()
    {
        var refused = new List<string>();
        await using var tools = new WorkspaceTools(Home, Project, (request, _) =>
        {
            refused.Add(request.ToolName);
            return Task.FromResult(false);
        });
        const string source = """
            from hermes_tools import write_file, terminal
            print('error' in write_file('no.md', 'denied'))
            print('error' in terminal('echo harmless'))
            """;
        var result = Result(await Run(source, enabled: tools.Definitions, dispatch: tools.ExecuteAsync));
        Assert.Equal(["write_file", "terminal"], refused);
        Assert.Equal("True\nTrue\n", result.GetProperty("output").GetString()!.ReplaceLineEndings("\n"));
        Assert.Equal(2, result.GetProperty("tool_calls_made").GetInt32());
        Assert.Equal(2, result.GetProperty("tool_errors").GetArrayLength());
        Assert.Empty(Directory.GetFileSystemEntries(Project));
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task TimeoutCollectsPartialOutputAndTerminatesTheRunner()
    {
        var response = await Run("import time\nprint('before timeout')\ntime.sleep(30)", Options with { TimeoutSeconds = 1 });
        Assert.True(response.IsError);
        var result = JsonSerializer.Deserialize<JsonElement>(response.Content);
        Assert.Equal("timeout", result.GetProperty("status").GetString());
        Assert.Contains("before timeout", result.GetProperty("output").GetString());
        Assert.Contains("timed out", result.GetProperty("error").GetString());
    }

    [Fact(SkipUnless = nameof(PythonAvailable), SkipType = typeof(CodeFixture), Skip = NeedsPython)]
    public async Task CancellationInterruptsAnActiveCallbackAndKillsItsInterpreter()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string code = """
            import os
            from hermes_tools import read_file
            read_file(str(os.getpid()))
            """;
        var task = Run(code, enabled: [Tool("read_file")], token: stop.Token, dispatch: async (call, token) =>
        {
            var args = JsonSerializer.Deserialize<JsonElement>(call.Arguments);
            entered.SetResult(int.Parse(args.GetProperty("path").GetString()!));
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { interrupted.SetResult(); }
            return new Hermes.Core.ToolResult("{}");
        });
        using var child = Process.GetProcessById(await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(8), Token));
        await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.True(child.HasExited);
    }
}
