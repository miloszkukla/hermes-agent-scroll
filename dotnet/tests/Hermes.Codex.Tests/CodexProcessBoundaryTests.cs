using System.Text;

namespace Hermes.Codex.Tests;

public sealed partial class CodexProcessTests
{
    [Fact]
    public async Task PrivateAccountAndGeneratedStateCanBeReopenedWithoutResumingOrdinaryFiles()
    {
        await (await Running()).DisposeAsync();
        foreach (var name in new[] { "auth.json", ".sandbox_migration", "installation_id", "state_5.sqlite",
            "state_5.sqlite-wal", "state_5.sqlite-shm", "logs_2.sqlite", "goals_1.sqlite", "memories_1.sqlite",
            "queue_1.sqlite" })
        {
            var path = Path.Join(Data, name);
            await File.WriteAllTextAsync(path, "synthetic fixture only", Token);
            Mode(path, PrivateFile);
        }
        await File.WriteAllTextAsync(Path.Join(_profile, "workspace.md"), "other synthetic profile data", Token);
        await using var reopened = await Running();
        reopened.Check();
        Assert.True(File.Exists(Path.Join(Data, "auth.json")));
        Assert.False(File.Exists(Path.Join(Data, "workspace.md")));
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("store")]
    [InlineData("marker")]
    [InlineData("private")]
    public async Task LiveSensitiveUseChecksEveryOwnedBoundary(string kind)
    {
        await using var owned = await Running();
        switch (kind)
        {
            case "profile":
                Directory.Move(_profile, _profile + ".old");
                Private(_profile);
                break;
            case "store":
                Directory.Move(Data, Data + ".old");
                Private(Data);
                break;
            case "marker": File.Delete(Path.Join(Owner, "owner")); break;
            case "private": Mode(Data, PrivateDirectory | UnixFileMode.OtherExecute); break;
        }
        Assert.Throws<IOException>(owned.Check);
        await owned.Completion.WaitAsync(TimeSpan.FromSeconds(6), Token);
    }

    [Fact]
    public async Task PendingPipeOperationsCannotKeepTheSandboxAlive()
    {
        await using var child = await Running();
        using var reader = new StreamReader(child.Output, Encoding.UTF8, leaveOpen: true);
        await Tell(child, 'i');
        Assert.Equal("waiting", await Next(reader));
        var read = child.Output.ReadAsync(new byte[4], Token).AsTask();
        var write = child.Input.WriteAsync(new byte[2 * 1024 * 1024], Token).AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(50), Token);
        Assert.False(read.IsCompleted);
        Assert.False(write.IsCompleted);
        await child.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(7), Token);
        await child.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var error = await Record.ExceptionAsync(() => Task.WhenAll(read, write).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.True(error is IOException or ObjectDisposedException);
        Assert.True(read.IsCompleted);
        Assert.True(write.IsCompleted);
        await using var next = await Running();
        next.Check();
    }

    [Fact]
    public async Task ProcessOwnerCannotExposeAnExecutableFromInsideItsOwnAccount()
    {
        await (await Running()).DisposeAsync();
        string path = Path.Join(Data, "auth.json");
        File.Copy(_selected, path);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => CodexProcess.OpenAsync(
            _profile, path, CodexOperation.Status, null, Allow, Token, allowNetwork: false));
        Assert.DoesNotContain(_profile, error.Message);
    }
}
