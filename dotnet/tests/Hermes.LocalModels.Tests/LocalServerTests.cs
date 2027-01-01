using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Hermes.LocalModels.Fixture;

namespace Hermes.LocalModels.Tests;

public sealed partial class LocalServerTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _home;
    private readonly string _binary;

    public LocalServerTests()
    {
        Assert.SkipUnless(LocalServerSupport.IsSupported, LocalServerSupport.Detail);
        _home = Directory.CreateTempSubdirectory("Hermes local test ");
        _binary = FakeServer.Prepare(_home.FullName);
    }

    public void Dispose() => _home.Delete(true);

    private LocalServerOptions Options(string scenario = "", int timeout = 15)
    {
        string path = Path.Combine(_home.FullName, $"small model;$(false) '{Guid.NewGuid():N}.gguf");
        File.WriteAllBytes(path, GgufFixture.Model());
        if (scenario.Length != 0) File.WriteAllText(path + ".scenario", scenario);
        return new(_binary, path, "fixture model", 4096, timeout);
    }

    private static FakeServer.Launch Metadata(LocalServerOptions options) =>
        JsonSerializer.Deserialize<FakeServer.Launch>(File.ReadAllText(options.ModelPath + ".launch"))!;

    private static string[] Trace(LocalServerOptions options) => File.ReadAllLines(options.ModelPath + ".trace");

    private static async Task WaitForAsync(Func<bool> ready)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(8))
            await Task.Delay(20, Token);
        Assert.True(ready(), "Timed out waiting for the local process fixture.");
    }

    private static bool Exited(int pid)
    {
        try
        {
            string status = File.ReadAllText($"/proc/{pid}/stat");
            return status[(status.LastIndexOf(')') + 2)] is 'Z' or 'X';
        }
        catch (IOException) { return true; }
    }

    private static void AssertClosed(LocalServer server, FakeServer.Launch metadata)
    {
        Assert.False(server.IsRunning);
        Assert.True(server.Completion.IsCompletedSuccessfully);
        Assert.Throws<InvalidOperationException>(server.GetApiKey);
        Assert.Throws<InvalidOperationException>(server.CreateClient);
        Assert.True(Exited(metadata.Pid));
        Assert.False(Directory.Exists(metadata.Directory));
    }

    [Fact]
    public async Task VerifiesTheActualModelWithIsolatedCredentialsAndASingleBoundedProbe()
    {
        var options = Options();
        int approvals = 0;
        await using var server = await LocalServer.StartAsync(options, _ => approvals++, Token);
        Assert.True(server.IsRunning);
        Assert.False(server.Completion.IsCompleted);
        Assert.Equal(2, approvals);
        var metadata = Metadata(options);
        Assert.True(metadata.PrivateKey);
        Assert.True(metadata.PrivateDirectory);
        Assert.True(metadata.CleanEnvironment);
        Assert.True(metadata.LiteralArguments);
        Assert.True(metadata.ClosedInput);
        Assert.Equal(options.Alias, metadata.Alias);
        Assert.Equal(4096, metadata.ContextLength);
        Assert.False(File.Exists(Path.Combine(metadata.Directory, "server.key")));
        Assert.Equal($"http://127.0.0.1:{metadata.Port}/v1", server.BaseUrl);
        Assert.Equal(options.Alias, server.Model);
        Assert.Equal(["denied", "models", "probe"], Trace(options));
        Assert.DoesNotContain(server.GetApiKey(), JsonSerializer.Serialize(server));
        Assert.DoesNotContain(server.GetApiKey(), server.ToString()!);

        using var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.GetApiKey());
        using var response = await client.GetAsync("models", Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Task.WhenAll(server.StopAsync(), server.StopAsync(), server.DisposeAsync().AsTask());
        AssertClosed(server, metadata);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("models", Token));
    }
}
