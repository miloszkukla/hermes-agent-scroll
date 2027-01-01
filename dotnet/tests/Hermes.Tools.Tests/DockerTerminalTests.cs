using System.Diagnostics;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

// This fixture records argv and simulates client behavior. It never evaluates model commands or contacts a daemon.
public sealed class DockerTerminalTests : ToolFixture
{
    private const string Image = "example.invalid/team/tools:3.1";
    private string Client => Path.Join(Root, "fixture docker");
    private string Arguments => Path.Join(Root, "run.args");

    private DockerTerminalOptions InstallClient()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        File.WriteAllText(Client, """
            #!/bin/sh
            set -eu
            base=$(dirname "$0")
            action="$5"
            printf '%s\000' "$@" > "$base/$action.args"
            env > "$base/$action.env"
            if [ "$action" = "rm" ]; then
              if [ -e "$base/fail-remove" ]; then exit 2; fi
              exit 0
            fi
            for arg do last="$arg"; done
            case "$last" in
              fixture-sleep) echo "$$" > "$base/started.pid"; exec sleep 45 ;;
              fixture-output) head -c 80000 /dev/zero | tr '\000' z; echo 'password=sample-secret' >&2 ;;
              fixture-error) echo "missing fake image" >&2; exit 125 ;;
              *) echo simulated ;;
            esac
            """.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(Client, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new DockerTerminalOptions(Image, Client);
    }

    private static string[] ReadArguments(string file) =>
        File.ReadAllText(file).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static string Value(string[] args, string name)
    {
        Assert.Single(args, x => x == name);
        return args[Array.IndexOf(args, name) + 1];
    }

    private async Task<Process> WaitForClientAsync()
    {
        var path = Path.Join(Root, "started.pid");
        for (var i = 0; i < 250; i++)
        {
            if (File.Exists(path) && int.TryParse(await File.ReadAllTextAsync(path, Token), out var pid))
                return Process.GetProcessById(pid);
            await Task.Delay(20, Token);
        }
        throw new TimeoutException("The fixture Docker client did not start.");
    }

    private string AssertRemoved()
    {
        var run = ReadArguments(Arguments);
        var name = Value(run, "--name");
        Assert.Matches("^hermes-job-[a-f0-9]{32}$", name);
        var remove = ReadArguments(Path.Join(Root, "rm.args"));
        Assert.Equal(run[..4], remove[..4]);
        Assert.Equal(["rm", "--force", "--volumes", name], remove[4..]);
        Assert.False(Directory.Exists(Value(run, "--config")));
        return name;
    }

    [Fact]
    public void OperatorMustConfigureAnImageAndCannotUseFlagsOrRelativeExecutables()
    {
        foreach (var image in new[] { "alpine", "alpine:3.20", "localhost:5000/dev/app:1", Image + "@sha256:" + new string('a', 64) })
            new DockerTerminalOptions(image).Validate();
        foreach (var image in new[] { "", "--privileged", "alpine\n", "a b", "a/../b", "/tmp/file", "test@host/image", "image@sha256:abc" })
            Assert.Throws<ArgumentException>(() => new DockerTerminalOptions(image).Validate());
        Assert.Throws<ArgumentException>(() => new DockerTerminalOptions(Image, "docker").Validate());
    }

    [Fact]
    public async Task IsolatedClientUsesOneNonrecursiveReadOnlyMountAndNoNetworkByDefault()
    {
        if (!OperatingSystem.IsLinux()) return;
        Seed("sub/input.md", "data");
        var approvals = new List<ApprovalRequest>();
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(true);
        }, docker: InstallClient());
        const string command = "echo 'quoted' > should-not-exist.md\nprintf -- '--network'";
        var result = await Run(tools, "terminal", new { command, workdir = "sub", timeout = 15 });
        Assert.Equal("simulated\n", result.GetProperty("output").GetString());
        Assert.False(File.Exists(Path.Join(Workspace, "sub", "should-not-exist.md")));
        var approval = Assert.Single(approvals);
        Assert.Contains("Docker", approval.Description);
        Assert.Contains($"{Workspace} → /workspace (read-only)", approval.Details);
        Assert.Contains("Network\ndisabled", approval.Details);
        Assert.Contains("15 seconds", approval.Details);
        Assert.Contains(Client, approval.Details);
        Assert.Contains(Image, approval.Details);
        Assert.EndsWith(command, approval.Details);
        var args = ReadArguments(Arguments);
        var config = Value(args, "--config");
        Assert.False(Directory.Exists(config));
        Assert.Contains(Value(args, "--name"), approval.Details);
        Assert.Equal("unix:///var/run/docker.sock", Value(args, "--host"));
        Assert.Equal("run", args[4]);
        Assert.Contains("--rm", args);
        Assert.Contains("--pull=never", args);
        Assert.Contains("--read-only", args);
        Assert.Equal("ALL", Value(args, "--cap-drop"));
        Assert.Equal("no-new-privileges", Value(args, "--security-opt"));
        Assert.Equal("none", Value(args, "--network"));
        Assert.Equal("128", Value(args, "--pids-limit"));
        Assert.Equal("1", Value(args, "--cpus"));
        Assert.Equal("1g", Value(args, "--memory"));
        Assert.DoesNotMatch("^0:", Value(args, "--user"));
        Assert.DoesNotContain(args, x => x is "--privileged" or "--volume" or "-v" or "--device");
        Assert.Equal($"type=bind,source={Workspace},target=/workspace,bind-recursive=disabled,readonly", Value(args, "--mount"));
        Assert.Equal("/workspace/sub", Value(args, "--workdir"));
        Assert.Equal("/bin/sh", Value(args, "--entrypoint"));
        Assert.Equal([Image, "-c", command], args[^3..]);
        var env = await File.ReadAllLinesAsync(Path.Join(Root, "run.env"), Token);
        Assert.Contains("HOME=" + config, env);
        Assert.All(env, entry => Assert.Contains(entry.Split('=')[0], new[] { "HOME", "PATH", "PWD", "SHLVL", "_" }));
    }

    [Fact]
    public async Task OnlyOperatorCanAllowWritingAndNetworkAccessAndEachCommandNeedsApproval()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = InstallClient() with { AllowNetwork = true, WritableWorkspace = true };
        var approvals = new List<ApprovalRequest>();
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(approvals.Count == 1);
        }, docker: options);
        var rejected = await Call(tools, "terminal", new { command = "noop", backend = "local", mount = "/", network = "host" });
        Assert.True(rejected.IsError);
        Assert.Empty(approvals);
        await Run(tools, "terminal", new { command = "noop" });
        var args = ReadArguments(Arguments);
        Assert.Equal("bridge", Value(args, "--network"));
        Assert.Equal($"type=bind,source={Workspace},target=/workspace,bind-recursive=disabled", Value(args, "--mount"));
        Assert.Contains("--read-only", args);
        Assert.Contains("read-write", Assert.Single(approvals).Details);
        Assert.Contains("bridge enabled", approvals[0].Details);
        File.Delete(Arguments);
        var denied = await Call(tools, "terminal", new { command = "noop", background = true });
        Assert.True(denied.IsError);
        Assert.Equal(2, approvals.Count);
        Assert.Contains("background", approvals[1].Description);
        Assert.False(File.Exists(Arguments));
    }

    [Fact]
    public async Task MissingClientAndImageErrorsNeverFallBackToLocalExecution()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = InstallClient();
        await using var absent = new WorkspaceTools(Home, Workspace, Allow, docker: options with { Executable = Client + ".missing" });
        Assert.True((await Call(absent, "terminal", new { command = "touch unexpected" })).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "unexpected")));
        Assert.False(File.Exists(Arguments));
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, docker: options);
        var result = await Call(tools, "terminal", new { command = "fixture-error" });
        Assert.True(result.IsError);
        Assert.Equal(125, JsonSerializer.Deserialize<JsonElement>(result.Content).GetProperty("exit_code").GetInt32());
        Assert.Contains("missing fake image", result.Content);
        Assert.False(Directory.Exists(Value(ReadArguments(Arguments), "--config")));
    }

    [Fact]
    public async Task UnsafeMountsAndProjectLocalClientsAreRejectedBeforeApproval()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = InstallClient();
        async Task Reject(string home, string workspace, string? executable = null)
        {
            var approvals = 0;
            await using var tools = new WorkspaceTools(home, workspace, (_, _) =>
            {
                approvals++;
                return Task.FromResult(false);
            }, docker: options with { Executable = executable ?? Client });
            var result = await Call(tools, "terminal", new { command = "noop" });
            Assert.True(result.IsError);
            Assert.Equal(0, approvals);
            Assert.False(File.Exists(Arguments));
        }

        await Reject(Path.Join(Workspace, "profiles", "default"), Workspace);
        await Reject(Home, Directory.CreateDirectory(Path.Join(Root, "comma,project")).FullName);
        await Reject(Home, Workspace, Seed("client", "local"));
        var alias = Directory.CreateSymbolicLink(Path.Join(Root, "alias"), Workspace);
        await Reject(Home, Directory.CreateDirectory(Path.Join(alias.FullName, "nested")).FullName);
        await Reject(Path.Join(alias.FullName, "profiles", "default"), Workspace);
        var link = File.CreateSymbolicLink(Path.Join(Root, "alias-client"), Client);
        await Reject(Home, Workspace, link.FullName);
        var protectedFile = Seed("sub/.env.local", "private");
        await Reject(Home, Workspace);
        File.Delete(protectedFile);
        Directory.CreateDirectory(Home);
        Directory.CreateSymbolicLink(Path.Join(Workspace, "profile"), Home);
        await Reject(Home, Workspace);
    }

    [Fact]
    public async Task MountIsRecheckedForNewLinksAfterApproval()
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(Home);
        var approvals = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            approvals++;
            Directory.CreateSymbolicLink(Path.Join(Workspace, "alias"), Home);
            return Task.FromResult(true);
        }, docker: InstallClient());
        Assert.True((await Call(tools, "terminal", new { command = "noop" })).IsError);
        Assert.Equal(1, approvals);
        Assert.False(File.Exists(Arguments));
    }

    [Fact]
    public async Task DockerOutputUsesTheSameLimitsAndSecretFilteringAsLocalCommands()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, docker: InstallClient());
        var result = await Run(tools, "terminal", new { command = "fixture-output" });
        Assert.True(result.GetProperty("truncated").GetBoolean());
        var output = result.GetProperty("output").GetString()!;
        Assert.InRange(output.Length, 50_000, 50_100);
        Assert.Contains("password=", output);
        Assert.DoesNotContain("sample-secret", output);
    }

    [Fact]
    public async Task CancellingForegroundExecutionKillsClientAndRemovesTheNamedContainer()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, docker: InstallClient());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = tools.ExecuteAsync(new ToolCall("id", "terminal", """{"command":"fixture-sleep","timeout":30}"""), cts.Token);
        using var client = await WaitForClientAsync();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.True(client.HasExited);
        AssertRemoved();
    }

    [Fact]
    public async Task TimeoutRemovesContainerWithAnIndependentCleanupToken()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, docker: InstallClient());
        var result = await Call(tools, "terminal", new { command = "fixture-sleep", timeout = 1 });
        Assert.True(result.IsError);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(result.Content).GetProperty("timed_out").GetBoolean());
        AssertRemoved();
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("shutdown")]
    [InlineData("failed-removal")]
    public async Task StoppingBackgroundJobsCleansUpAndReportsRemovalErrors(string action)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, docker: InstallClient());
        var started = await Run(tools, "terminal", new { command = "fixture-sleep", background = true, timeout = 30 });
        using var client = await WaitForClientAsync();
        ToolResult? result = null;
        if (action == "shutdown")
            await tools.DisposeAsync();
        else
        {
            if (action == "failed-removal") await File.WriteAllTextAsync(Path.Join(Root, "fail-remove"), "", Token);
            var id = started.GetProperty("session_id").GetString();
            result = await Call(tools, "process_manage", new { action = "kill", session_id = id });
        }
        Assert.True(client.HasExited);
        var name = AssertRemoved();
        if (action == "failed-removal")
        {
            Assert.True(result!.IsError);
            Assert.Contains($"Could not confirm removal of Docker container {name}", result.Content);
        }
        else if (result != null)
        {
            Assert.False(result.IsError, result.Content);
            Assert.Equal("killed", JsonSerializer.Deserialize<JsonElement>(result.Content).GetProperty("status").GetString());
        }
    }
}
