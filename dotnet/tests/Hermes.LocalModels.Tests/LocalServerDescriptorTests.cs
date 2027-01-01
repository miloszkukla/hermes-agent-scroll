namespace Hermes.LocalModels.Tests;

public sealed partial class LocalServerTests
{
    private static bool Holds(string path) => Directory.EnumerateFiles("/proc/self/fd")
        .Any(file => new FileInfo(file).LinkTarget == path);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReusedApprovalCannotLaunchAReplacementEvenWhenBytesAreIdentical(bool replaceBinary)
    {
        var options = Options();
        using var engine = LocalFiles.OpenExecutable(options.Executable, Token);
        using var model = LocalFiles.OpenModel(options.ModelPath, Token);
        var reviewed = new LocalServerOptions(engine, model, options.Alias, 4096);
        string path = replaceBinary ? engine.Path : model.Path;
        File.Move(path, path + ".approved");
        File.Copy(path + ".approved", path);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalServer.StartAsync(reviewed, _ => { }, Token));
        Assert.Contains("changed", error.Message);
        Assert.False(File.Exists(options.ModelPath + ".pid"));
        Assert.False(Holds(path));
    }

    [Fact]
    public async Task RenamingModelBetweenCheckAndExecCannotRedirectTheServerToNewWeights()
    {
        var options = Options();
        string moved = options.ModelPath + ".approved.gguf";
        using var engine = LocalFiles.OpenExecutable(options.Executable, Token);
        using var model = LocalFiles.OpenModel(options.ModelPath, Token);
        var reviewed = new LocalServerOptions(engine, model, options.Alias, 4096);
        int checks = 0;
        await using var server = await LocalServer.StartAsync(reviewed, _ =>
        {
            // Simulate a rename immediately after the final path check. The host normally
            // also rejects this during its post-launch lease verification.
            if (++checks != 1) return;
            File.Move(options.ModelPath, moved);
            File.WriteAllBytes(options.ModelPath, GgufFixture.Model(name: "Replacement"));
        }, Token);
        Assert.True(File.Exists(moved + ".pid"));
        Assert.False(File.Exists(options.ModelPath + ".pid"));
        Assert.True(server.IsRunning);
    }

    [Fact]
    public async Task SupervisorRetainsIndependentDescriptorsUntilCompletion()
    {
        var options = Options();
        LocalServerOptions reviewed;
        LocalServer server;
        using (var engine = LocalFiles.OpenExecutable(options.Executable, Token))
        using (var model = LocalFiles.OpenModel(options.ModelPath, Token))
        {
            reviewed = new(engine, model, options.Alias, 4096);
            server = await LocalServer.StartAsync(reviewed, token =>
            {
                engine.Recheck(token);
                model.Recheck(token);
            }, Token);
        }

        await using (server)
        {
            Assert.True(Holds(options.Executable));
            Assert.True(Holds(options.ModelPath));
        }
        Assert.False(Holds(options.Executable));
        Assert.False(Holds(options.ModelPath));
    }
}
