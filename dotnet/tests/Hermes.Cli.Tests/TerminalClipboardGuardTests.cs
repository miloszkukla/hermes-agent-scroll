using Hermes.Storage;

namespace Hermes.Cli.Tests;

public sealed class TerminalClipboardGuardTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Helper(CliFixture f, string script)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        string file = Path.Combine(f.Root, "xclip");
        File.WriteAllText(file, "#!/bin/sh\n" + script + "\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    [Theory]
    [InlineData("SSH_CONNECTION")]
    [InlineData("SSH_CLIENT")]
    [InlineData("SSH_TTY")]
    [InlineData("MOSH_CONNECTION")]
    [InlineData("REMOTEHOST")]
    [InlineData("WSL_INTEROP")]
    [InlineData("WSL_DISTRO_NAME")]
    [InlineData("XDG_SESSION_REMOTE")]
    public void RemoteSessionsCannotAccessTheLocalDesktopClipboard(string name)
    {
        Assert.True(TerminalClipboard.Remote(key => key == name ? "1" : null));
        Assert.False(TerminalClipboard.Remote(key => key == "XDG_SESSION_REMOTE" ? "no" : null));
    }

    [Theory]
    [InlineData("localhost:10.0")]
    [InlineData("127.0.0.1:0")]
    [InlineData("example.invalid:0")]
    [InlineData(":0\n")]
    [InlineData("::0")]
    [InlineData(":3:4")]
    [InlineData(":1.")]
    [InlineData(":")]
    [InlineData("")]
    public void OnlyLocalNumberedDisplaysAreAccepted(string value)
    {
        Assert.False(TerminalClipboard.LocalDisplay(value));
        Assert.True(TerminalClipboard.LocalDisplay(":0"));
        Assert.True(TerminalClipboard.LocalDisplay(":61.1"));
    }

    [Fact]
    public async Task UntrustedLookupPermissionsAndDisplayNeverStartTheHelper()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string actual = Helper(f, """echo 1 >> "$0.calls" """);
        string link = actual + ".link";
        File.CreateSymbolicLink(link, actual);
        foreach (var backend in new[]
        {
            TerminalClipboard.ForX11Fixture("xclip", ":1"),
            TerminalClipboard.ForX11Fixture(actual, "localhost:10.0"),
            TerminalClipboard.ForX11Fixture(link, ":1"),
            TerminalClipboard.ForX11Fixture(actual, ":1", "relative-authority")
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => backend.ReadAsync(Token));
        File.SetUnixFileMode(actual, File.GetUnixFileMode(actual) | UnixFileMode.OtherWrite);
        await Assert.ThrowsAsync<InvalidOperationException>(() => TerminalClipboard.ForX11Fixture(actual, ":1").ReadAsync(Token));
        Assert.False(File.Exists(actual + ".calls"));
        Assert.False(File.Exists(link + ".calls"));
    }

    [Fact]
    public async Task InvalidOrTooLargeTextGetsNoProcessAndNoPartialCopy()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f, """echo 1 >> "$0.calls" """);
        var backend = TerminalClipboard.ForX11Fixture(helper, ":1");
        foreach (string value in new[] { "prefix\0suffix", new string('λ', CopyResponse.MaxTextBytes / 2 + 1), "" })
            await Assert.ThrowsAsync<InvalidDataException>(() => backend.WriteAsync(value, Token));
        Assert.False(File.Exists(helper + ".calls"));
    }

    [Fact]
    public async Task AFailedHelperCannotLeakCommandOutputIntoErrors()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f, """
            echo private-failure >&2
            echo private-output
            exit 7
            """);
        var backend = TerminalClipboard.ForX11Fixture(helper, ":1");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => backend.ReadAsync(Token));
        Assert.DoesNotContain("private", error.ToString());
        Assert.DoesNotContain(f.Root, error.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ABlockedClipboardOwnerIsCancelledOrTimedOutWithoutLeavingAHelper(bool write, bool cancel)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new CliFixture();
        string helper = Helper(f, """
            printf '%s' "$$" > "$0.pid"
            exec /bin/sleep 120
            """);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var clipboard = TerminalClipboard.ForX11Fixture(helper, ":1", timeout: TimeSpan.FromSeconds(cancel ? 15 : 2));
        Task operation = write ? clipboard.WriteAsync(new string('x', CopyResponse.MaxTextBytes), stop.Token) :
            clipboard.ReadAsync(stop.Token);
        if (cancel)
        {
            using var until = CancellationTokenSource.CreateLinkedTokenSource(Token);
            until.CancelAfter(TimeSpan.FromSeconds(10));
            while (!File.Exists(helper + ".pid")) await Task.Delay(20, until.Token);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(10), Token));
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation.WaitAsync(TimeSpan.FromSeconds(10), Token));
            Assert.Contains("timed out", error.Message);
        }
        string pid = await File.ReadAllTextAsync(helper + ".pid", Token);
        for (int i = 0; i < 50 && Directory.Exists("/proc/" + pid); i++) await Task.Delay(50, Token);
        Assert.False(Directory.Exists("/proc/" + pid));
    }
}
