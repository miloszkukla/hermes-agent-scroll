using System.Text;

namespace Hermes.Application.Tests;

public sealed partial class WorkspaceReferencesTests
{
    private static byte[] ImagePixel => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Theory]
    [InlineData("/image \"docs/small card.png\"")]
    [InlineData("  /IMAGE 'docs/small card.png'")]
    [InlineData(@"/image ./docs/small\ card.png")]
    public async Task ImageCommandStagesOnlyNormalizedPixelsFromTheSelectedFile(string command)
    {
        var path = Put("docs/small card.png");
        File.WriteAllBytes(path, [.. ImagePixel, .. "untrusted trailer"u8]);
        var read = await _host.ReadWorkspaceImageAsync(_id, command, _workspace, Token);
        Assert.Equal("small card.png", read.File.Name);
        Assert.Equal("image/png", read.File.MediaType);
        Assert.Equal((1, 1), (read.Width, read.Height));
        var png = Convert.FromBase64String(read.File.DataBase64);
        Assert.Equal(png.Length, read.Bytes);
        Assert.DoesNotContain("untrusted trailer", Encoding.UTF8.GetString(png));
        Assert.DoesNotContain(read.File.DataBase64, read.ToString());
        var absolute = await _host.ReadWorkspaceImageAsync(null, $"/image \"{path}\"", _workspace, Token);
        Assert.Equal(read, absolute);
        Assert.Empty(_host.Store.Messages(_id));
        Assert.Equal(0, _providerCalls);
    }

    [Theory]
    [InlineData("/image")]
    [InlineData("/image ''")]
    [InlineData("/image 'missing.png")]
    [InlineData("/image \"photo.png\" comment")]
    [InlineData("/image photo.png extra")]
    [InlineData("/image photo.png\ncomment")]
    [InlineData("/image p\u202ehoto.png")]
    [InlineData("/image p\u200bhoto.png")]
    [InlineData("/image ~/photo.png")]
    [InlineData("/image https://private.invalid/photo.png")]
    [InlineData("/image file:///photo.png")]
    [InlineData("/image //private/share/photo.png")]
    [InlineData(@"/image \\private\share\photo.png")]
    public async Task ImageCommandRejectsUnclearOrNonlocalRequests(string command)
    {
        Assert.True(ImageCommand.Matches(command));
        Assert.False(ImageCommand.Matches("/images list"));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => _host.ReadWorkspaceImageAsync(_id, command, _workspace, Token));
        Assert.Equal(ImageCommand.Usage, error.Message);
        Assert.Equal(0, _providerCalls);
    }

    [Theory]
    [InlineData("credentials.png")]
    [InlineData(".hidden.png")]
    [InlineData(".git/photo.png")]
    [InlineData(".hermes/photo.png")]
    [InlineData("ignored/photo.png")]
    [InlineData("not-image.txt")]
    [InlineData("mismatch.jpg")]
    [InlineData("malformed.png")]
    [InlineData("large.png")]
    public async Task ImageCommandRejectsUnsafeEntriesWithNoUntrustedBytesInErrors(string name)
    {
        Put(".gitignore", "ignored/\n");
        var path = Put(name, "sensitive-image-data");
        if (name != "malformed.png") File.WriteAllBytes(path, ImagePixel);
        if (name == "large.png")
        {
            using var stream = File.OpenWrite(path);
            stream.SetLength(Attachments.MaxFileBytes + 1);
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            _host.ReadWorkspaceImageAsync(_id, "/image " + name, _workspace, Token));
        Assert.DoesNotContain(path, error.Message);
        Assert.DoesNotContain("sensitive-image-data", error.Message);
        Assert.Equal(0, _providerCalls);
    }

    [Fact]
    public async Task ImageCommandCannotCrossWorkspaceOrFollowLocalOrExternalLinks()
    {
        string outside = _root.CreateSubdirectory("work-alike").FullName;
        var external = Path.Combine(outside, "file.png");
        File.WriteAllBytes(external, ImagePixel);
        Task<InvalidDataException> Reject(string path) => Assert.ThrowsAsync<InvalidDataException>(() =>
            _host.ReadWorkspaceImageAsync(_id, $"/image \"{path}\"", _workspace, Token));
        await Reject("../work-alike/file.png");
        await Reject(external);
        await Reject(Path.Combine(_workspace, "..", "work-alike", "file.png"));
        if (OperatingSystem.IsWindows()) return;
        var local = Path.Combine(_workspace, "file.png");
        File.WriteAllBytes(local, ImagePixel);
        File.CreateSymbolicLink(Path.Combine(_workspace, "local.png"), local);
        File.CreateSymbolicLink(Path.Combine(_workspace, "external.png"), external);
        Directory.CreateSymbolicLink(Path.Combine(_workspace, "outside"), outside);
        await Reject("local.png");
        await Reject("external.png");
        await Reject("outside/file.png");
        Assert.Equal(0, MakeHardLink(external, Path.Combine(_workspace, "hard.png")));
        await Reject("hard.png");
        Assert.Equal(0, MakeFifo(Path.Combine(_workspace, "pipe.png"), 0x180));
        await Reject("pipe.png");
    }

    [Fact]
    public async Task ImageCommandProtectsTheProfileEvenWhenItsParentIsTheChosenWorkspace()
    {
        var path = Path.Combine(_host.Profile.Home, "private.png");
        File.WriteAllBytes(path, ImagePixel);
        var command = $"/image \"{path}\"";
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _host.ReadWorkspaceImageAsync(null, command, _host.Profile.Root, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _host.ReadWorkspaceImageAsync(null, command, _host.Profile.Home, Token));
        Assert.Equal(0, _providerCalls);
    }

    [Fact]
    public async Task ImageCommandRequiresSameActiveWorkspaceAndHonorsCancellation()
    {
        File.WriteAllBytes(Put("file.png"), ImagePixel);
        const string command = "/image file.png";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ReadWorkspaceImageAsync(null, command, null, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ReadWorkspaceImageAsync(_id, command, _root.FullName, Token));
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.ReadWorkspaceImageAsync(_id, command, _workspace, canceled.Token));
        _host.Store.Archive(_id, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ReadWorkspaceImageAsync(_id, command, _workspace, Token));
        Assert.Equal(0, _providerCalls);
    }
}

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task ImageCommandRefusesToReadWhileAnotherClientOwnsTheTurn()
    {
        var chat = _host.CreateInteractiveChat(workspace: _workspace);
        using var observer = new AgentHost(_profile, _ => throw new InvalidOperationException("No provider expected."));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var active = Signal();
        var release = Signal();
        _provider.Respond = async (_, token) =>
        {
            active.SetResult();
            await release.Task.WaitAsync(token);
            return new("assistant", "Done");
        };
        var turn = _host.SendAsync(chat.Id, "Hold the chat", cancellationToken: deadline.Token);
        await active.Task.WaitAsync(deadline.Token);
        try
        {
            Assert.True(observer.ChatInUse(chat.Id));
            const string command = "/image nonexistent.png";
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                observer.ReadWorkspaceImageAsync(chat.Id, command, _workspace, deadline.Token));
            Assert.Equal(ImageCommand.Hint, error.Message);
        }
        finally
        {
            release.TrySetResult();
            await turn;
        }
        Assert.Single(_provider.Requests);
    }
}
