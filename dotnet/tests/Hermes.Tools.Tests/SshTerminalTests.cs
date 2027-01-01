using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

// One test temporarily substitutes a private, unconnected agent socket in the test process.
[CollectionDefinition("SSH fixture environment", DisableParallelization = true)]
public sealed class SshEnvironmentCollection;

[Collection("SSH fixture environment")]
public sealed class SshTerminalTests : ToolFixture
{
    private const string Host = "build.example.invalid";
    private const string User = "runner";
    private const string FixtureKey = "fixture-only identity data";
    private string Client => Path.Join(Root, "fixture ssh");
    private string KnownHosts => Path.Join(Root, "known hosts");
    private string Identity => Path.Join(Root, "identity file");
    private string Arguments => Path.Join(Root, "ssh.args");

    private SshTerminalOptions InstallClient()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        // This records argv and simulates client status. It never evaluates the command or contacts a server.
        File.WriteAllText(Client, """
            #!/bin/sh
            set -eu
            base=$(dirname "$0")
            printf '%s\000' "$@" > "$base/ssh.args"
            env > "$base/ssh.env"
            for arg do last="$arg"; done
            case "$last" in
              *fixture-sleep*) echo "$$" > "$base/started.pid"; exec sleep 45 ;;
              *fixture-output*) head -c 80000 /dev/zero | tr '\000' z; echo 'password=sample-secret' >&2 ;;
              *fixture-denied*) echo 'Host key verification failed.' >&2; exit 255 ;;
              *) echo simulated ;;
            esac
            """.ReplaceLineEndings("\n"));
        File.WriteAllText(KnownHosts, "fixture-only host data");
        File.WriteAllText(Identity, FixtureKey);
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(Client, owner | UnixFileMode.UserExecute);
        File.SetUnixFileMode(KnownHosts, owner);
        File.SetUnixFileMode(Identity, owner);
        return new SshTerminalOptions(Host, User, "/srv/example app", 2222, Identity, KnownHosts, Client);
    }

    private string[] ReadArguments() => File.ReadAllText(Arguments).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private async Task<Process> WaitForClientAsync()
    {
        var path = Path.Join(Root, "started.pid");
        for (var i = 0; i < 250; i++)
        {
            if (File.Exists(path) && int.TryParse(await File.ReadAllTextAsync(path, Token), out var pid))
                return Process.GetProcessById(pid);
            await Task.Delay(20, Token);
        }
        throw new TimeoutException("The fixture SSH client did not start.");
    }

    [Fact]
    public void OperatorMustSelectASingleDestinationAndBackend()
    {
        var options = new SshTerminalOptions(Host, User);
        options.Validate();
        (options with { Host = "127.0.0.1", RemoteDirectory = "/" }).Validate();
        (options with { Host = "2001:db8::1", RemoteDirectory = "~/folder with spaces" }).Validate();
        foreach (var host in new[] { "", "-o", "host\n", "a b", "host:22", "user@host", "ssh://host", "[::1]" })
            Assert.Throws<ArgumentException>(() => (options with { Host = host }).Validate());
        foreach (var user in new[] { "", "login@host", "user options", "-l", "name\n" })
            Assert.Throws<ArgumentException>(() => (options with { User = user }).Validate());
        foreach (var directory in new[] { "", "relative", "/srv/../", "//other", "~someone", "/tmp\ncommand", "/test\\sub" })
            Assert.Throws<ArgumentException>(() => (options with { RemoteDirectory = directory }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { Port = 0 }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { Port = 65536 }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { IdentityFile = "relative" }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { KnownHostsFile = Path.Join(Root, "known-%h") }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { Executable = "ssh" }).Validate());
        Assert.Throws<ArgumentException>(() => new WorkspaceTools(Home, Workspace, Allow, docker: new("alpine"), ssh: options));
    }

    [Fact]
    public async Task PrivateKeyModeIsNoninteractiveAndSendsOneQuotedCommandToTheApprovedHost()
    {
        if (!OperatingSystem.IsLinux()) return;
        var approvals = new List<ApprovalRequest>();
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(true);
        }, ssh: InstallClient());
        var schema = Assert.Single(tools.Definitions, item => item.Name == "terminal");
        Assert.Contains("SSH", schema.Description);
        Assert.DoesNotContain("\"host\"", schema.ParametersJson);
        const string command = "printf 'quoted'; touch marker";
        var result = await Run(tools, "terminal", new { command, workdir = "release's dir", timeout = 25 });
        Assert.Equal("simulated\n", result.GetProperty("output").GetString());
        var approval = Assert.Single(approvals);
        Assert.Contains("SSH", approval.Description);
        Assert.Contains($"{User}@{Host} (port 2222)", approval.Details);
        Assert.Contains("strict verification", approval.Details);
        Assert.Contains("/srv/example app/release's dir", approval.Details);
        Assert.Contains(KnownHosts, approval.Details);
        Assert.Contains(Identity, approval.Details);
        Assert.Contains("25 seconds", approval.Details);
        Assert.Contains("leave processes running", approval.Details);
        Assert.EndsWith(command, approval.Details);
        Assert.DoesNotContain(FixtureKey, approval.Details);

        var args = ReadArguments();
        Assert.Equal(["-F", "none", "-T", "-n", "-a", "-x"], args[..6]);
        for (var i = 6; i < args.Length - 7; i += 2)
            Assert.Equal("-o", args[i]);
        foreach (var option in new[]
        {
            "BatchMode=yes", "StrictHostKeyChecking=yes", "GlobalKnownHostsFile=none", "UpdateHostKeys=no",
            "VerifyHostKeyDNS=no", "PreferredAuthentications=publickey", "PasswordAuthentication=no",
            "KbdInteractiveAuthentication=no", "NumberOfPasswordPrompts=0", "PermitLocalCommand=no",
            "ClearAllForwardings=yes", "ControlPath=none", "IdentitiesOnly=yes", "IdentityAgent=none",
            $"UserKnownHostsFile=\"{KnownHosts}\"", $"IdentityFile=\"{Identity}\""
        }) Assert.Single(args, item => item == option);
        Assert.Equal(["-p", "2222", "-l", User, "--", Host], args[^7..^1]);
        Assert.Equal("""cd '/srv/example app/release'"'"'s dir' && exec /bin/sh -c 'printf '"'"'quoted'"'"'; touch marker'""", args[^1]);
        Assert.DoesNotContain(args, arg => arg.Contains(Workspace) || arg.Contains(Home) || arg.Contains(FixtureKey));
        var env = await File.ReadAllLinesAsync(Path.Join(Root, "ssh.env"), Token);
        Assert.Contains("SSH_ASKPASS_REQUIRE=never", env);
        Assert.All(env, entry => Assert.Contains(entry.Split('=')[0], new[] { "SSH_ASKPASS_REQUIRE", "PATH", "PWD", "SHLVL", "_" }));
        Assert.False(File.Exists(Path.Join(Workspace, "marker")));
        Assert.False(File.Exists(Path.Join(Root, "marker")));
    }

    [Fact]
    public async Task AgentModeSelectsOnlyTheLocalAgentAndSupportsTheRemoteHome()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = InstallClient() with { RemoteDirectory = "~", IdentityFile = null };
        var saved = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        var address = Path.Join(Root, "fixture.sock");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(address));
        try
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", address);
            await using var tools = new WorkspaceTools(Home, Workspace, Allow, ssh: options);
            await Run(tools, "terminal", new { command = "pwd", workdir = "sub" });
            var args = ReadArguments();
            Assert.Contains("IdentitiesOnly=no", args);
            Assert.Contains("IdentityFile=none", args);
            Assert.Contains("-a", args);
            Assert.DoesNotContain(Identity, string.Join(" ", args));
            Assert.Equal("""cd "$HOME"'/sub' && exec /bin/sh -c 'pwd'""", args[^1]);
            Assert.Contains("SSH_AUTH_SOCK=" + address, await File.ReadAllLinesAsync(Path.Join(Root, "ssh.env"), Token));
            File.Delete(Arguments);
            using var projectSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            projectSocket.Bind(new UnixDomainSocketEndPoint(Path.Join(Workspace, "project.sock")));
            var outside = Directory.CreateDirectory(Path.Join(Root, "outside"));
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", Path.Join(outside.FullName, "..", "workspace", "project.sock"));
            Assert.True((await Call(tools, "terminal", new { command = "pwd" })).IsError);
            Assert.False(File.Exists(Arguments));
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", null);
            Assert.True((await Call(tools, "terminal", new { command = "pwd" })).IsError);
            Assert.False(File.Exists(Arguments));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", saved);
        }
    }

    [Fact]
    public async Task HostOverridesUnsafeDirectoriesAndMissingApprovalCannotLaunchAClient()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = InstallClient();
        var approvals = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            approvals++;
            return Task.FromResult(false);
        }, ssh: options);
        var rejected = await Call(tools, "terminal", new { command = "pwd", host = "other", port = 33, backend = "local" });
        Assert.True(rejected.IsError);
        foreach (var workdir in new[] { "..", "/absolute", "sub/../child", "~/other", "path\nother", "a\\b" })
            Assert.True((await Call(tools, "terminal", new { command = "pwd", workdir })).IsError);
        Assert.Equal(0, approvals);
        Assert.True((await Call(tools, "terminal", new { command = "pwd" })).IsError);
        Assert.True((await Call(tools, "terminal", new { command = "pwd", background = true })).IsError);
        Assert.Equal(2, approvals);
        Assert.False(File.Exists(Arguments));
        await using var readOnly = new WorkspaceTools(Home, Workspace, ssh: options);
        await using var noWorkspace = new WorkspaceTools(Home, null, Allow, ssh: options);
        Assert.DoesNotContain(readOnly.Definitions, tool => tool.Name == "terminal");
        Assert.DoesNotContain(noWorkspace.Definitions, tool => tool.Name == "terminal");
    }

    [Fact]
    public async Task KeyTrustAndClientPathsCannotBeSuppliedByTheWorkspaceOrProfile()
    {
        if (!OperatingSystem.IsLinux()) return;
        var options = InstallClient();
        var approvals = 0;
        async Task Reject(SshTerminalOptions invalid)
        {
            await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
            {
                approvals++;
                return Task.FromResult(true);
            }, ssh: invalid);
            var result = await Call(tools, "terminal", new { command = "touch unexpected" });
            Assert.True(result.IsError);
            Assert.Equal(0, approvals);
            Assert.False(File.Exists(Arguments));
            Assert.False(File.Exists(Path.Join(Workspace, "unexpected")));
        }
        await Reject(options with { KnownHostsFile = Seed("known_hosts", "workspace") });
        await Reject(options with { IdentityFile = Seed("identity", "workspace") });
        await Reject(options with { Executable = Seed("ssh", "workspace") });
        Directory.CreateDirectory(Home);
        var profileFile = Path.Join(Home, "trust");
        await File.WriteAllTextAsync(profileFile, "profile", Token);
        await Reject(options with { KnownHostsFile = profileFile });
        var alias = File.CreateSymbolicLink(Path.Join(Root, "alias"), Client);
        await Reject(options with { Executable = alias.FullName });
        await Reject(options with { Executable = Client + ".missing" });
        await Reject(options with { KnownHostsFile = KnownHosts + ".missing" });
        await Reject(options with { IdentityFile = Identity + ".missing" });
        File.SetUnixFileMode(Identity, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        await Reject(options);
        File.SetUnixFileMode(Identity, UnixFileMode.UserRead);
        await File.WriteAllTextAsync(KnownHosts, "", Token);
        await Reject(options);
    }

    [Theory]
    [InlineData("client")]
    [InlineData("identity")]
    [InlineData("trust")]
    public async Task ChangesDuringApprovalInvalidateTheLaunch(string modified)
    {
        if (!OperatingSystem.IsLinux()) return;
        var approvals = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            approvals++;
            var path = modified switch { "client" => Client, "identity" => Identity, _ => KnownHosts };
            File.AppendAllText(path, "\nchanged\n");
            return Task.FromResult(true);
        }, ssh: InstallClient());
        var result = await Call(tools, "terminal", new { command = "pwd" });
        Assert.True(result.IsError);
        Assert.Contains("changed during approval", result.Content);
        Assert.Equal(1, approvals);
        Assert.False(File.Exists(Arguments));
    }

    [Fact]
    public async Task ConnectionFailuresDoNotFallBackAndOutputIsBoundedAndRedacted()
    {
        if (!OperatingSystem.IsLinux()) return;
        var approvals = 0;
        await using var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            approvals++;
            return Task.FromResult(true);
        }, ssh: InstallClient());
        var failed = await Call(tools, "terminal", new { command = "fixture-denied; touch unexpected" });
        Assert.True(failed.IsError);
        Assert.Equal(255, JsonSerializer.Deserialize<JsonElement>(failed.Content).GetProperty("exit_code").GetInt32());
        Assert.Contains("Host key verification failed", failed.Content);
        Assert.False(File.Exists(Path.Join(Workspace, "unexpected")));
        var bounded = await Run(tools, "terminal", new { command = "fixture-output" });
        Assert.True(bounded.GetProperty("truncated").GetBoolean());
        var output = bounded.GetProperty("output").GetString()!;
        Assert.InRange(output.Length, 50_000, 50_100);
        Assert.Contains("password=", output);
        Assert.DoesNotContain("sample-secret", output);
        Assert.Equal(2, approvals);
    }

    [Fact]
    public async Task TimeoutWarnsAboutRemoteWorkAfterLocalTermination()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, ssh: InstallClient());
        var result = await Call(tools, "terminal", new { command = "fixture-sleep", timeout = 1 });
        Assert.True(result.IsError);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(result.Content).GetProperty("timed_out").GetBoolean());
        Assert.Contains("remote host", result.Content);
    }

    [Fact]
    public async Task CancellationTerminatesTheLocalClient()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, ssh: InstallClient());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = tools.ExecuteAsync(new ToolCall("id", "terminal", """{"command":"fixture-sleep","timeout":30}"""), cts.Token);
        using var client = await WaitForClientAsync();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.True(client.HasExited);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundCommandsStopTheirClientOnShutdownOrManualStop(bool shutdown)
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var tools = new WorkspaceTools(Home, Workspace, Allow, ssh: InstallClient());
        var started = await Run(tools, "terminal", new { command = "fixture-sleep", background = true, timeout = 30 });
        using var client = await WaitForClientAsync();
        var id = started.GetProperty("session_id").GetString();
        var jobs = await Run(tools, "process_manage", new { action = "list" });
        Assert.DoesNotContain(Host, jobs.GetRawText());
        Assert.DoesNotContain("/srv/example app", jobs.GetRawText());
        if (shutdown)
            await tools.DisposeAsync();
        else
        {
            var stopped = await Run(tools, "process_manage", new { action = "kill", session_id = id });
            Assert.Equal("killed", stopped.GetProperty("status").GetString());
            Assert.Contains("remote host", stopped.GetProperty("error").GetString());
        }
        Assert.True(client.HasExited);
    }
}
