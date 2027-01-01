using System.Security.Cryptography;
using System.Text;
using Hermes.Core;

namespace Hermes.Codex.Tests;

public sealed partial class CodexProcessTests : IClassFixture<CodexProcessFixture>, IDisposable
{
    private readonly DirectoryInfo _root;
    private readonly string _profile, _selected;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Owner => Path.Join(_profile, "codex-app-server");
    private string Data => Path.Join(Owner, "state");

    public CodexProcessTests(CodexProcessFixture fixture)
    {
        Assert.SkipUnless(fixture.Supported, "A non-root Linux user with static C compiler and working bubblewrap is required.");
        _root = Directory.CreateTempSubdirectory("HermesSandbox-");
        _profile = _root.CreateSubdirectory("private").FullName;
        _selected = Path.Join(_root.FullName, "selected executable");
        File.Copy(fixture.Image, _selected);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_profile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(_selected, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    private static Task<bool> Allow(ApprovalRequest request, CancellationToken token) => Task.FromResult(true);

    private Task<CodexProcess?> Open(ApprovalHandler? approval = null) =>
        CodexProcess.OpenAsync(_profile, _selected, CodexOperation.Status, null, approval ?? Allow, Token, allowNetwork: false);

    private static async Task<string?> Next(StreamReader reader) =>
        await reader.ReadLineAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token);

    private static async Task Tell(CodexProcess process, char command)
    {
        await process.Input.WriteAsync(new byte[] { (byte)command }, Token);
        await process.Input.FlushAsync(Token);
    }

    [Fact]
    public async Task IsolatedProbeUsesOnlyExplicitPathsAndFlagsAndAcceptsStdio()
    {
        string digest = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(_selected, Token)));
        await using var child = await Open((approval, _) =>
        {
            Assert.Equal("codex_start", approval.ToolName);
            Assert.Contains("Operation   Status", approval.Details);
            Assert.Contains("Profile   private", approval.Details);
            Assert.Contains(Data, approval.Details);
            Assert.Contains(_selected, approval.Details);
            Assert.Contains(digest, approval.Details);
            Assert.Contains("no network", approval.Details);
            Assert.False(Directory.Exists(Owner));
            return Task.FromResult(true);
        });
        Assert.NotNull(child);
        Assert.True(child.IsRunning);
        using var reader = new StreamReader(child.Output, Encoding.UTF8, leaveOpen: true);
        Assert.Equal("isolated", await Next(reader));
        child.Check();
        await Tell(child, 'w');
        Assert.Equal("ok", await Next(reader));
        Assert.True(File.Exists(Path.Join(Data, ".sandbox_migration")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Join(Data, "skills")));
        child.Check();
        await Tell(child, 's');
        Assert.Equal("ok", await Next(reader));
        await Tell(child, 'q');
        await child.Completion.WaitAsync(TimeSpan.FromSeconds(8), Token);
        Assert.False(child.IsRunning);
        Assert.Throws<IOException>(child.Check);
    }

    public void Dispose() => _root.Delete(true);
}
