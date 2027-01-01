using System.Diagnostics;
using System.IO.Pipes;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed class LivePipeProcessTests
{
    private const string PeerVariable = "HERMES_SYNTHETIC_LIVE_PEER";
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private static string Root(string nonce) => Path.Combine(Path.GetTempPath(), "HermesLivePeer-" + nonce);
    private static string Control(string nonce) => "test-" + nonce[..20];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProcessStartInfo Child() =>
        new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(LivePipeProcessTests).Assembly.Location, "-method",
                typeof(LivePipeProcessTests).FullName + "." + nameof(PeerProcess) }
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForeignOwnerExitsWithoutLeavingAReusableInvitation(bool crash)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        if (!crash || OperatingSystem.IsWindows())
        {
            await ObserveOwnerAsync(crash);
            return;
        }

        // SIGKILL bypasses the Unix listener's unlink. Run both test peers with their own
        // short TMPDIR so even a hard exit leaves nothing in the system pipe directory.
        var sandbox = Directory.CreateTempSubdirectory("lp");
        try
        {
            var start = Child();
            start.Environment["TMPDIR"] = sandbox.FullName;
            start.Environment[PeerVariable] = "crash:" + sandbox.Name;
            using var harness = Process.Start(start)!;
            try
            {
                await harness.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
                Assert.Equal(0, harness.ExitCode);
            }
            finally
            {
                if (!harness.HasExited) harness.Kill(entireProcessTree: true);
                await harness.WaitForExitAsync(Token);
            }
        }
        finally { sandbox.Delete(true); }
    }

    private static async Task ObserveOwnerAsync(bool crash)
    {
        string nonce = Guid.NewGuid().ToString("N");
        string root = Root(nonce);
        var profile = new Profile(root);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var store = new SessionStore(profile.SessionsPath);
            string id = store.Create().Id;
            var head = store.Append(id, new("user", "Synthetic question"));
            var start = Child();
            start.Environment[PeerVariable] = nonce;
            var runtime = Directory.CreateDirectory(Path.Combine(root, "peer-runtime"));
            start.Environment["XDG_RUNTIME_DIR"] = runtime.FullName;
            // Deliver the synthetic invitation over a private fixture channel, never argv, environment or logs.
            using var control = new NamedPipeServerStream(Control(nonce), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, Options | PipeOptions.FirstPipeInstance);
            using var peer = Process.Start(start)!;
            try
            {
                var ready = control.WaitForConnectionAsync(timeout.Token);
                var exit = peer.WaitForExitAsync(timeout.Token);
                Assert.Same(ready, await Task.WhenAny(ready, exit));
                await ready;
                using var input = new StreamReader(control, leaveOpen: true);
                string invitation = (await input.ReadLineAsync(timeout.Token))!;
                var receipt = new TaskCompletionSource<LivePipeFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                var viewer = LivePipe.ObserveAsync(profile, store, id, invitation, frame =>
                {
                    if (frame.Revision > 0) receipt.TrySetResult(frame);
                }, timeout.Token);
                var frame = await receipt.Task.WaitAsync(timeout.Token);
                Assert.Equal(head.Sequence, frame.BaseSequence);
                Assert.Equal("Synthetic preview λ", frame.Text);
                if (crash)
                {
                    peer.Kill(entireProcessTree: true);
                    await Assert.ThrowsAsync<IOException>(() => viewer);
                }
                else
                {
                    await control.WriteAsync(new byte[] { 1 }, timeout.Token);
                    await viewer;
                }
                await exit;
                if (!crash) Assert.Equal(0, peer.ExitCode);
                Assert.Single(store.Messages(id));
                using var replacement = LivePipe.Create(profile, store, id);
                Assert.NotEqual(invitation, replacement.Invitation);
                using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                reconnect.CancelAfter(TimeSpan.FromMilliseconds(300));
                var error = await Record.ExceptionAsync(() =>
                    LivePipe.ObserveAsync(profile, store, id, invitation, _ => Assert.Fail(), reconnect.Token));
                Assert.True(error is IOException or OperationCanceledException);
                Assert.False(replacement.Connected);
                replacement.Dispose();
                await replacement.Completion.WaitAsync(timeout.Token);
            }
            finally
            {
                if (!peer.HasExited) peer.Kill(entireProcessTree: true);
                await peer.WaitForExitAsync(Token);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PeerProcess()
    {
        if (Environment.GetEnvironmentVariable(PeerVariable) is not { } nonce) return;
        if (nonce.StartsWith("crash:lp", StringComparison.Ordinal))
        {
            Assert.Equal(nonce[6..], new DirectoryInfo(Path.GetTempPath()).Name);
            await ObserveOwnerAsync(crash: true);
            return;
        }
        if (!Guid.TryParseExact(nonce, "N", out _)) return;
        Assert.True(Directory.Exists(Path.Combine(Root(nonce), "peer-runtime")));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var profile = new Profile(Root(nonce));
        using var store = new SessionStore(profile.SessionsPath);
        var chat = Assert.Single(store.List());
        long head = Assert.Single(store.Messages(chat.Id)).Sequence;
        using var pipe = LivePipe.Create(profile, store, chat.Id);
        using var control = new NamedPipeClientStream(".", Control(nonce), PipeDirection.InOut, Options);
        await control.ConnectAsync(limit.Token);
        using var output = new StreamWriter(control, leaveOpen: true) { AutoFlush = true };
        await output.WriteLineAsync(pipe.Invitation.AsMemory(), limit.Token);
        pipe.Publish(head, "Synthetic preview λ");
        await control.ReadExactlyAsync(new byte[1], limit.Token);
        pipe.Dispose();
        await pipe.Completion.WaitAsync(limit.Token);
    }
}
