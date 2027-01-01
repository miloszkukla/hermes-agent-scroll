using System.Diagnostics;
using System.Text;
using Hermes.Core;

namespace Hermes.Codex.Tests;

public sealed partial class CodexProcessTests
{
    private static async Task AssertLocked(string directory, bool expected)
    {
        ProcessStartInfo start = new("/usr/bin/flock")
        {
            ArgumentList = { "-n", "-E", "77", "-x", directory, "/usr/bin/true" },
            WorkingDirectory = "/", UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        using var probe = Process.Start(start)!;
        probe.StandardInput.Close();
        await probe.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(expected ? 77 : 0, probe.ExitCode);
    }

    private async Task<CodexProcess> Running()
    {
        var child = await Open();
        Assert.NotNull(child);
        try
        {
            using var reader = new StreamReader(child.Output, Encoding.UTF8, leaveOpen: true);
            Assert.Equal("isolated", await Next(reader));
            return child;
        }
        catch
        {
            await child.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task CompetingLaunchAndIndependentWriterRefusedUntilStubbornProcessExits()
    {
        Assert.SkipUnless(File.Exists("/usr/bin/flock") && File.Exists("/usr/bin/true"), "Requires system flock.");
        await using var child = await Running();
        using var reader = new StreamReader(child.Output, Encoding.UTF8, leaveOpen: true);
        await Tell(child, 'i');
        Assert.Equal("waiting", await Next(reader));
        await AssertLocked(_profile, true);
        await AssertLocked(Data, true);
        int attempts = 0;
        Task<bool> Competing(ApprovalRequest request, CancellationToken token)
        {
            attempts++;
            return Task.FromResult(true);
        }
        var busy = await Assert.ThrowsAsync<CodexAccessException>(() => Open(Competing));
        Assert.Contains("exclusive", busy.Message);
        var shutdown = child.DisposeAsync().AsTask();
        Assert.False(child.IsRunning);
        Assert.False(child.Completion.IsCompleted);
        await AssertLocked(Data, true);
        await Assert.ThrowsAsync<CodexAccessException>(() => Open(Competing));
        Assert.Equal(0, attempts);
        await Task.WhenAll(shutdown, child.DisposeAsync().AsTask(), child.Completion)
            .WaitAsync(TimeSpan.FromSeconds(8), Token);
        await AssertLocked(_profile, false);
        await AssertLocked(Data, false);
        await using var next = await Running();
        next.Check();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExitRemovesDescendantAndDoesNotAffectIndependentProfile(bool force)
    {
        var other = Path.Join(_root.FullName, "other");
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(other, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var independent = await CodexProcess.OpenAsync(other, _selected, CodexOperation.Chat, "model",
            Allow, Token, allowNetwork: false);
        Assert.NotNull(independent);
        await using var first = await Running();
        using var reader = new StreamReader(first.Output, Encoding.UTF8, leaveOpen: true);
        await Tell(first, 'f');
        Assert.Equal("ok", await Next(reader));
        string marker = Path.Join(Data, "installation_id");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        while (!File.Exists(marker) || new FileInfo(marker).Length < 2)
            await Task.Delay(TimeSpan.FromMilliseconds(10), limit.Token);
        if (force)
        {
            await Tell(first, 'i');
            Assert.Equal("waiting", await Next(reader));
            await first.DisposeAsync();
        }
        else await Tell(first, 'q');
        await first.Completion.WaitAsync(TimeSpan.FromSeconds(6), Token);
        long length = new FileInfo(marker).Length;
        await Task.Delay(TimeSpan.FromMilliseconds(200), Token);
        Assert.Equal(length, new FileInfo(marker).Length);
        independent.Check();
        Assert.False(File.Exists(Path.Join(other, "codex-app-server", "state", "installation_id")));
        Assert.Empty(Directory.GetFiles(Path.Join(other, "codex-app-server", "state")));
    }

    [Fact]
    public async Task CancellationDuringReviewReleasesTheLeaseAndRejectsLateConsent()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = CodexProcess.OpenAsync(_profile, _selected, CodexOperation.Login, null, (_, _) =>
        {
            entered.SetResult();
            return result.Task;
        }, cancellation.Token, allowNetwork: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(6), Token);
        await Assert.ThrowsAsync<CodexAccessException>(() => Open());
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(5), Token));
        result.SetResult(true);
        Assert.False(Directory.Exists(Owner));
        await using var next = await Running();
        next.Check();
    }

    [Fact]
    public async Task CancellationAtApprovalCannotPublishAnUnownedProcess()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CodexProcess.OpenAsync(
            _profile, _selected, CodexOperation.Status, null, (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(true);
            }, cancellation.Token, allowNetwork: false));
        Assert.False(Directory.Exists(Owner));
        await using var next = await Running();
        next.Check();
    }

    [Fact]
    public async Task PostLaunchConfigurationInjectionEndsTheSessionAndPreventsAnotherApproval()
    {
        await using var process = await Running();
        using var reader = new StreamReader(process.Output, Encoding.UTF8, leaveOpen: true);
        await Tell(process, 'c');
        Assert.Equal("ok", await Next(reader));
        Assert.Throws<IOException>(process.Check);
        await process.Completion.WaitAsync(TimeSpan.FromSeconds(6), Token);
        bool reviewed = false;
        await Assert.ThrowsAsync<IOException>(() => Open((_, _) =>
        {
            reviewed = true;
            return Task.FromResult(true);
        }));
        Assert.False(reviewed);
    }
}
