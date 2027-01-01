using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Hermes.LocalModels.Fixture;

namespace Hermes.LocalModels.Tests;

public sealed partial class LocalServerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WatchdogReclaimsDescendantsOnShutdownAndUnexpectedEngineDeath(bool crash)
    {
        var options = Options("tree");
        await using var server = await LocalServer.StartAsync(options, _ => { }, Token);
        await WaitForAsync(() => File.Exists(options.ModelPath + ".child"));
        int descendant = int.Parse(File.ReadAllText(options.ModelPath + ".child"));
        Assert.False(Exited(descendant));
        if (crash)
        {
            File.WriteAllText(options.ModelPath + ".stop", "");
            await server.Completion.WaitAsync(TimeSpan.FromSeconds(8), Token);
        }
        else await server.StopAsync();
        AssertClosed(server, Metadata(options));
        await WaitForAsync(() => Exited(descendant));
    }

    [Theory]
    [InlineData("tree-loading")]
    [InlineData("tree")]
    public async Task KillingOnlyTheOwnerStopsTheEngineAndItsChildButKeepsAnotherSessionAlive(string mode)
    {
        await using var unrelated = await LocalServer.StartAsync(Options(), _ => { }, Token);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var options = Options(mode);
        string root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var start = new ProcessStartInfo(Path.Combine(root, "dotnet"))
        {
            UseShellExecute = false,
            WorkingDirectory = _home.FullName,
            ArgumentList = { typeof(FakeServer).Assembly.Location, "--owner", options.Executable, options.ModelPath }
        };
        start.Environment.Clear();
        start.Environment["HOME"] = _home.FullName;
        start.Environment["TMPDIR"] = _home.FullName;
        start.Environment["LLAMA_ARG_HOST"] = "0.0.0.0";
        start.Environment["HERMES_PRIVATE_SETTING"] = "synthetic-private-value";
        start.Environment["OPENAI_API_KEY"] = "fixture-only";
        start.Environment["API_SERVER_KEY"] = "fixture-only";
        start.Environment["HTTP_PROXY"] = $"http://{proxy.LocalEndpoint}";
        using var owner = Process.Start(start)!;
        int descendant;
        FakeServer.Launch metadata;
        try
        {
            await WaitForAsync(() => owner.HasExited || File.Exists(options.ModelPath + ".child") &&
                (mode == "tree-loading" || File.Exists(options.ModelPath + ".ready")));
            Assert.False(owner.HasExited);
            descendant = int.Parse(File.ReadAllText(options.ModelPath + ".child"));
            metadata = Metadata(options);
            Assert.False(Exited(descendant));
            Assert.False(Exited(metadata.Pid));
            Assert.True(metadata.CleanEnvironment);
            Assert.Equal(mode == "tree-loading", File.Exists(Path.Combine(metadata.Directory, "server.key")));
            Assert.False(proxy.Pending());
        }
        finally
        {
            if (!owner.HasExited) owner.Kill(entireProcessTree: false);
            await owner.WaitForExitAsync(Token);
        }
        await WaitForAsync(() => Exited(metadata.Pid) && Exited(descendant));
        Assert.False(File.Exists(Path.Combine(metadata.Directory, "server.key")));
        Assert.True(unrelated.IsRunning);
        Assert.False(unrelated.Completion.IsCompleted);
    }
}
