using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Gateway.Fixture;

namespace Hermes.Gateway.Tests;

public sealed class SshGatewayTests : IDisposable
{
    const string Command = "~/tools/hermes";
    const string Alias = "operator@work-box";
    static CancellationToken Token => TestContext.Current.CancellationToken;
    readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("Hermes SSH ");
    readonly ConcurrentQueue<(string[] Args, int Pid)> _calls = [];

    public void Dispose() => _home.Delete(true);

    void Set(string file, string value = "") => File.WriteAllText(Path.Combine(_home.FullName, file), value);

    SshGateway Gateway(bool start = false) => new(Alias, "Research", 2201, Command, start,
        new SshProgram(Path.Combine(_home.FullName, "ssh"), Launch));

    Process Launch(ProcessStartInfo options)
    {
        Assert.False(options.UseShellExecute);
        Assert.True(options.RedirectStandardInput && options.RedirectStandardError && options.RedirectStandardOutput);
        Assert.Equal("never", options.Environment["SSH_ASKPASS_REQUIRE"]);
        Assert.DoesNotContain("API_SERVER_KEY", options.Environment.Keys);
        Assert.DoesNotContain("HERMES_REMOTE_BEARER_TOKEN", options.Environment.Keys);
        var args = options.ArgumentList.ToArray();
        options.FileName = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!,
            "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        options.ArgumentList.Insert(0, typeof(FakeSsh).Assembly.Location);
        var child = Process.Start(options)!;
        _calls.Enqueue((args, child.Id));
        return child;
    }

    static string Grant(int port, string ticket = "private-ticket", string profileId = "default") =>
        JsonSerializer.Serialize(new
        {
            state = "ready", ticket, protocol = "hermes-gateway-v1",
            protocols = new[] { "hermes-gateway-v1", "hermes-gateway-ticket." + ticket },
            url = $"ws://127.0.0.1:{port}/api/ws",
            endpoint = new
            {
                api_origin = $"http://127.0.0.1:{port}", profile_name = "Research", profile_id = profileId,
                instance_id = "instance", runtime_protocol = 1, capabilities = new[] { "session-authority-v1" }
            }
        });

    static void AssertExited(int pid)
    {
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.HasExited);
        }
        catch (ArgumentException) { } // The child has already been reaped.
    }

    [Theory]
    [InlineData("work-box", null, null, "hermes")]
    [InlineData("operator@work-box", "Research", 2201, "~/tools/hermes")]
    [InlineData("operator@::1", "default", 22, "/opt/my-tools/hermes-dotnet")]
    [InlineData("127.0.0.1", "abc_123-test", 65535, "/bin/hermes")]
    public void SettingsCanBeValidatedWithoutStartingSsh(string target, string? profile, int? port, string command)
    {
        GatewayClient.ValidateSshAddress(target, profile, port, command);
        Assert.Equal("https://gateway.invalid/prefix/",
            GatewayClient.ValidateRemoteAddress(new Uri("https://gateway.invalid/prefix")).AbsoluteUri);
        Assert.Throws<ArgumentException>(() => GatewayClient.ValidateRemoteAddress(new Uri("https://a.invalid/?q=1")));
    }

    [Theory]
    [InlineData("-oProxyCommand=bad", null, null, "hermes")]
    [InlineData("user@-alias", null, null, "hermes")]
    [InlineData("user@@alias", null, null, "hermes")]
    [InlineData("user@host:2222", null, null, "hermes")]
    [InlineData("ssh://host", null, null, "hermes")]
    [InlineData("a host", null, null, "hermes")]
    [InlineData("host\n", null, null, "hermes")]
    [InlineData("host", "bad;name", null, "hermes")]
    [InlineData("host", "--profile", null, "hermes")]
    [InlineData("host", "", null, "hermes")]
    [InlineData("host", null, 0, "hermes")]
    [InlineData("host", null, 65536, "hermes")]
    [InlineData("host", null, null, "hermes --flag")]
    [InlineData("host", null, null, "~/bin/$(cmd)")]
    [InlineData("host", null, null, "/tmp/../bin/hermes")]
    [InlineData("host", null, null, "~/bin//hermes")]
    [InlineData("host", null, null, "hermes;echo")]
    public void InvalidTargetsAndRemoteShellSyntaxFailBeforeLaunch(string target, string? profile, int? port, string command)
    {
        Assert.ThrowsAny<ArgumentException>(() => GatewayClient.ValidateSshAddress(target, profile, port, command));
    }

    [Theory]
    [InlineData("state", "\"failed\"")]
    [InlineData("state", "\"draining\"")]
    [InlineData("url", "\"ws://localhost:9000/api/ws\"")]
    [InlineData("url", "\"ws://127.0.0.1:9000/api/ws?ticket=private-ticket\"")]
    [InlineData("url", "\"ws://127.0.0.1:9000/a/../api/ws\"")]
    [InlineData("endpoint.profile_name", "\"research\"")]
    [InlineData("endpoint.profile_id", "null")]
    [InlineData("endpoint.instance_id", "\"\"")]
    [InlineData("endpoint.api_origin", "\"http://127.0.0.1:9001\"")]
    [InlineData("endpoint.runtime_protocol", "2")]
    [InlineData("endpoint.capabilities", "[]")]
    [InlineData("protocols", "[\"hermes-gateway-v1\",null,\"hermes-gateway-ticket.private-ticket\"]")]
    public void InvalidGrantCannotSelectAnotherAuthority(string path, string replacement)
    {
        var data = JsonNode.Parse(Grant(9000))!;
        var parts = path.Split('.');
        (parts.Length == 1 ? data : data["endpoint"]!)[parts.Last()] = JsonNode.Parse(replacement);
        var error = Assert.Throws<InvalidDataException>(() => Gateway().Parse(JsonSerializer.SerializeToElement(data), false));
        Assert.DoesNotContain("private-ticket", error.ToString());
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.2", false)]
    [InlineData("127.1", false)]
    [InlineData("gateway.invalid", false)]
    public void UpstreamGrantRequiresACanonicalLoopbackEndpoint(string host, bool valid)
    {
        var grant = JsonNode.Parse(Grant(9000).Replace("127.0.0.1", host))!;
        grant["state"] = "draining";
        grant["reason_code"] = "restart_wait";
        grant["endpoint"]!.AsObject().Remove("profile_name");
        var element = JsonSerializer.SerializeToElement(grant);
        if (valid) Assert.Equal(host, Gateway().Parse(element, false).Endpoint.Host);
        else Assert.Throws<InvalidDataException>(() => Gateway().Parse(element, false));
    }

    [Theory]
    [InlineData(false, " --start")]
    [InlineData(true, "")]
    public async Task StartingRequiresAProbeAndRespectsServiceOwnership(bool serviceSession, string flag)
    {
        Set("probe.json", JsonSerializer.Serialize(new
        {
            protocol = 1, purposes = new[] { "interactive" }, windows_service_session = serviceSession
        }));
        Set("grant.json", Grant(9000));
        var dial = await Gateway(start: true).AttachAsync(false, Token);
        Assert.Equal("private-ticket", dial.Ticket);
        Assert.Equal([$"{Command} gateway tickets --probe --json", $"{Command} --profile Research gateway attach{flag} --json"],
            _calls.Select(call => call.Args.Last()));
    }

    [Fact]
    public async Task FailedProbeDoesNotAttemptToStartOrInstallSoftware()
    {
        Set("probe.json", """{"protocol":1,"purposes":["other"],"windows_service_session":false}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => Gateway(start: true).AttachAsync(false, Token));
        Assert.Equal($"{Command} gateway tickets --probe --json", Assert.Single(_calls).Args.Last());
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("malformed")]
    public async Task FailedCommandDoesNotExposeDiagnosticsOrOpenATunnel(string mode)
    {
        if (mode == "reject") Set("rejected");
        Set("grant.json", mode switch
        {
            "duplicate" => """{"state":"ready",""" + Grant(9000)[1..],
            "oversized" => Grant(9000) + new string(' ', 65537),
            _ => "private-ticket"
        });
        await using var client = new GatewayClient();
        var error = await Record.ExceptionAsync(() => client.ConnectSshAsync(Gateway(), Token));
        if (mode == "reject") Assert.IsType<IOException>(error);
        else Assert.IsType<InvalidDataException>(error);
        Assert.DoesNotContain("private-", error!.ToString());
        AssertExited(Assert.Single(_calls).Pid);
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData("stall-command", 1)]
    [InlineData("stall-tunnel", 2)]
    public async Task CancellationReapsBothAttachAndForwardingProcesses(string mode, int count)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Set(mode);
        Set("grant.json", Grant(9000));
        await using var client = new GatewayClient();
        var pending = client.ConnectSshAsync(Gateway(), stop.Token);
        try
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(Token);
            waiting.CancelAfter(TimeSpan.FromSeconds(15));
            while (_calls.Count != count && !pending.IsCompleted) await Task.Delay(10, waiting.Token);
        }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(count, _calls.Count);
        Assert.All(_calls, call => AssertExited(call.Pid));
        Assert.False(client.IsConnected);
    }

    static async Task<Peer> HandshakeAsync(TestGateway server, string ticket, Task connect)
    {
        var handshake = server.HandshakeAsync(ticket);
        if (await Task.WhenAny(handshake, connect) == connect) await connect;
        return await handshake.WaitAsync(TimeSpan.FromSeconds(15), Token);
    }

    [Fact]
    public async Task PrivateForwardingUpgradesOnIPv6Loopback()
    {
        Assert.SkipUnless(System.Net.Sockets.Socket.OSSupportsIPv6, "Requires IPv6 loopback.");
        await using var server = await TestGateway.StartAsync(ipv6: true);
        await using var client = new GatewayClient();
        Set("grant.json", Grant(server.Endpoint.Port).Replace("127.0.0.1", "[::1]"));
        var connect = client.ConnectSshAsync(Gateway(), Token);
        await HandshakeAsync(server, "private-ticket", connect);
        await connect;
        Assert.True(client.IsConnected);
        Assert.Equal(["-W", $"[::1]:{server.Endpoint.Port}", "--", Alias], _calls.Last().Args.TakeLast(4));
        await client.DisposeAsync();
        Assert.All(_calls, call => AssertExited(call.Pid));
    }

    [Fact]
    public async Task PrivateForwardingUsesFreshGrantsAndReapsEveryProcess()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        Set("grant.json", Grant(server.Endpoint.Port, "first-ticket"));
        var connect = client.ConnectSshAsync(Gateway(), Token);
        var first = await HandshakeAsync(server, "first-ticket", connect);
        await connect;
        var scope = client.ConnectionScope;
        await first.MountAsync(client, sequence: 4);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReconnectAsync("manual-ticket", Token));
        Assert.True(client.IsConnected);

        Set("grant.json", Grant(server.Endpoint.Port, "second-ticket"));
        var reconnect = client.ReconnectAsync(Token);
        var next = await HandshakeAsync(server, "second-ticket", reconnect);
        AssertExited(_calls.ElementAt(1).Pid);
        var since = await next.RequestAsync("session.events.since");
        Assert.Equal(4, since.Params.GetProperty("last_sequence").GetInt64());
        await next.ResultAsync(since, new { snapshot_required = true });
        await next.ReplySnapshotAsync(await next.RequestAsync("session.resume"), sequence: 6);
        await reconnect;
        Assert.Equal(scope, client.ConnectionScope);
        Assert.DoesNotContain(Alias, scope);
        Assert.DoesNotContain("ticket", scope);
        Assert.Equal(4, _calls.Count);
        foreach (var (args, _) in _calls)
        {
            Assert.Equal(["-T", "-a", "-x"], args.Take(3));
            foreach (var required in new[] { "StrictHostKeyChecking=yes", "BatchMode=yes", "ClearAllForwardings=yes",
                "PermitLocalCommand=no", "ControlMaster=no", "ControlPath=none", "UpdateHostKeys=no", "ForkAfterAuthentication=no" })
                Assert.Contains(required, args);
            Assert.DoesNotContain(args, arg => arg.Contains("-ticket"));
            Assert.DoesNotContain("-L", args);
            if (args.Contains("-W"))
                Assert.Equal(["-p", "2201", "-W", $"127.0.0.1:{server.Endpoint.Port}", "--", Alias], args.TakeLast(6));
            else
                Assert.Equal(["-p", "2201", "--", Alias, $"{Command} --profile Research gateway attach --json"], args.TakeLast(5));
        }
        await client.DisposeAsync();
        Assert.All(_calls, call => AssertExited(call.Pid));
    }

    [Theory]
    [InlineData("first-ticket", "default")]
    [InlineData("second-ticket", "unrelated-profile")]
    public async Task ReplayAndProfileChangesFailBeforeASecondTunnel(string ticket, string profile)
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        Set("grant.json", Grant(server.Endpoint.Port, "first-ticket"));
        var connect = client.ConnectSshAsync(Gateway(), Token);
        await HandshakeAsync(server, "first-ticket", connect);
        await connect;
        Set("grant.json", Grant(server.Endpoint.Port, ticket, profile));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReconnectAsync(Token));
        Assert.False(client.IsConnected);
        Assert.Equal(3, _calls.Count);
        Assert.Single(_calls, call => call.Args.Contains("-W"));
        Assert.All(_calls, call => AssertExited(call.Pid));
    }
}
