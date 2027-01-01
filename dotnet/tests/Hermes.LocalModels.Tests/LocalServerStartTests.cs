namespace Hermes.LocalModels.Tests;

public sealed partial class LocalServerTests
{
    [Theory]
    [InlineData("exit")]
    [InlineData("open")]
    [InlineData("wrong-key")]
    [InlineData("wrong-model")]
    [InlineData("redirect")]
    [InlineData("redirect-chat")]
    [InlineData("reject")]
    [InlineData("large")]
    [InlineData("empty")]
    public async Task DiscoveryAndGenerationMustBothBeAuthenticatedWithoutRedirects(string scenario)
    {
        var options = Options(scenario);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalServer.StartAsync(options, _ => { }, Token));
        var metadata = Metadata(options);
        Assert.True(Exited(metadata.Pid));
        Assert.False(Directory.Exists(metadata.Directory));
        Assert.DoesNotContain(_home.FullName, error.ToString());
        Assert.DoesNotMatch("[0-9a-f]{64}", error.ToString());
        Assert.Null(error.InnerException);
        string[] trace = File.Exists(options.ModelPath + ".trace") ? Trace(options) : [];
        Assert.DoesNotContain("redirected", trace);
        Assert.DoesNotContain("chat", trace);
        Assert.DoesNotContain("cookie", trace);
        if (scenario is "redirect-chat" or "reject" or "large" or "empty")
            Assert.Single(trace, item => item == "probe");
        else
            Assert.DoesNotContain("probe", trace);
    }

    [Theory]
    [InlineData("warming")]
    [InlineData("flood")]
    public async Task HandlesLoadingAndDrainsLogsWithoutReplayingTheReadinessGeneration(string scenario)
    {
        var options = Options(scenario) with { ContextLength = null };
        await using var server = await LocalServer.StartAsync(options, _ => { }, Token);
        Assert.True(server.IsRunning);
        Assert.Equal(8192, Metadata(options).ContextLength);
        var trace = Trace(options);
        if (scenario == "warming") Assert.Equal(2, trace.Count(item => item == "loading"));
        Assert.Single(trace, item => item == "probe");
        Assert.DoesNotContain("cookie", trace);
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("block")]
    public async Task StartupCancellationStopsTheOwnedProcessAndRemovesItsKey(string scenario)
    {
        var options = Options(scenario);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var startup = LocalServer.StartAsync(options, _ => { }, stop.Token);
        try
        {
            await WaitForAsync(() => File.Exists(options.ModelPath + (scenario == "block" ? ".trace" : ".pid")) &&
                (scenario != "block" || Trace(options).Contains("probe")));
            Assert.True(File.Exists(Path.Combine(Metadata(options).Directory, "server.key")));
        }
        finally { await stop.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup);
        var metadata = Metadata(options);
        Assert.False(Directory.Exists(metadata.Directory));
        Assert.True(Exited(metadata.Pid));
        Assert.False(Holds(options.Executable));
        Assert.False(Holds(options.ModelPath));
    }

    [Fact]
    public async Task TheDeadlineIsDistinctFromUserCancellation()
    {
        var options = Options("hang", 1);
        await Assert.ThrowsAsync<TimeoutException>(() => LocalServer.StartAsync(options, _ => { }, Token));
        if (File.Exists(options.ModelPath + ".pid"))
        {
            var metadata = Metadata(options);
            Assert.False(Directory.Exists(metadata.Directory));
            Assert.True(Exited(metadata.Pid));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task IdentityChecksOnBothSidesOfSpawnInvalidateAChangedPlan(int failAt)
    {
        var options = Options("hang");
        int checks = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => LocalServer.StartAsync(options, _ =>
        {
            if (++checks == failAt) throw new IOException("private-file-detail");
        }, Token));
        Assert.Equal(failAt, checks);
        Assert.DoesNotContain("private-file-detail", error.ToString());
        Assert.Contains("changed", error.Message);
        if (File.Exists(options.ModelPath + ".pid"))
        {
            Assert.Equal(2, failAt);
            var metadata = Metadata(options);
            Assert.False(Directory.Exists(metadata.Directory));
            Assert.True(Exited(metadata.Pid));
        }
    }

    [Fact]
    public async Task PrecancelledOrInvalidPlansNeverSpawn()
    {
        var options = Options();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await stop.CancelAsync();
        int checks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalServer.StartAsync(options, _ => checks++, stop.Token));
        foreach (var invalid in new[]
        {
            options with { Executable = "llama-server" }, options with { ModelPath = "relative.gguf" },
            options with { Alias = "model,another" }, options with { Alias = "--host" },
            options with { ContextLength = 4095 }, options with { ContextLength = 131073 },
            options with { StartupTimeoutSeconds = 0 }
        })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => LocalServer.StartAsync(invalid, _ => checks++, Token));
        Assert.Equal(0, checks);
        Assert.False(File.Exists(options.ModelPath + ".pid"));
    }
}
