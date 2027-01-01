using System.Text;
using Hermes.Mcp;

namespace Hermes.Application.Tests;

public sealed partial class McpPolicyFileTests : IDisposable
{
    private const string Original = """{"enabled":true,"mcp_servers":{"reader":{"command":"never-run","args":["private-fixture"],"enabled":true}}}""";
    private static readonly string Updated = McpPickerPolicy.SetEnabled(Original, "reader", false);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesMcpCommit");
    private readonly Profile _profile;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Policy => Path.Join(_profile.Home, "mcp.json");
    private string Settings => _profile.SettingsPath;
    private string Writer => Path.Join(_profile.Home, "settings.lock");
    private string[] Stages => Directory.GetFiles(_profile.Home, ".hermes-mcp-*.tmp");

    public McpPolicyFileTests() => _profile = new Profile(_root.FullName, "synthetic");

    private McpPolicyFile Review()
    {
        File.WriteAllText(Policy, Original);
        return McpPolicyFile.Open(_profile, Token);
    }

    [Fact]
    public void EmptyProfileStaysEmptyAndCannotAcquireAConfiguration()
    {
        using var file = McpPolicyFile.Open(_profile, Token);
        Assert.Null(file.Json);
        Assert.Equal(_profile.Load(), file.Settings);
        file.Verify();
        var called = false;
        Assert.Throws<IOException>(() => file.Save(Original, () => called = true, Token));
        Assert.False(called);
        Assert.Empty(Directory.GetFileSystemEntries(_profile.Home));
        Assert.Throws<ObjectDisposedException>(() => file.Verify());
    }

    [Fact]
    public void SettingsAreParsedFromTheCapturedBytesAndNeverReopenedForTheHost()
    {
        File.WriteAllText(Settings, """{"maxIterations":29}""", new UTF8Encoding(true, true));
        using var file = Review();
        Assert.Equal(_profile.Load(), file.Settings);
        Profile.WriteAtomic(Settings, """{"maxIterations":30}""");
        Assert.Equal(29, file.Settings.MaxIterations);
        Assert.Equal(30, _profile.Load().MaxIterations);
        Assert.Throws<IOException>(() => file.Verify());
        file.Dispose();
        Assert.Throws<ObjectDisposedException>(() => file.Settings);
        Profile.WriteAtomic(Settings, """{"maxIterations":0,"model":"private-fixture"}""");
        var error = Assert.Throws<IOException>(() => McpPolicyFile.Open(_profile, Token));
        Assert.DoesNotContain("private-fixture", error.ToString());
    }

    [Fact]
    public void ANewPauseAtTheFinalCheckRetainsItsSafeExceptionType()
    {
        using var file = Review();
        Assert.Throws<DispatchPausedException>(() => file.Save(Updated, () => throw new DispatchPausedException(), Token));
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public void MissingFileIsBoundToAbsence()
    {
        using var file = McpPolicyFile.Open(_profile, Token);
        File.WriteAllText(Policy, Original);
        Assert.Throws<IOException>(() => file.Verify());
        Assert.Throws<IOException>(() => file.Save(Updated, () => { }, Token));
        Assert.Equal(Original, File.ReadAllText(Policy));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreservesBomExactTextAndModeAndRetiresAfterOneWrite(bool bom)
    {
        string before = " \n" + Original + "\r\n";
        string after = "\t" + Updated + "\n";
        var encoding = new UTF8Encoding(bom, true);
        File.WriteAllText(Policy, before, encoding);
        File.WriteAllText(Settings, "{}", encoding);
        using var file = McpPolicyFile.Open(_profile, Token);
        Assert.False(File.Exists(Writer));
        Assert.Equal(before, file.Json);
        Assert.DoesNotContain("private-fixture", file.ToString()!);
        file.Verify();
        int calls = 0;
        file.Save(after, () => calls++, Token);
        Assert.Equal(1, calls);
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(after)), File.ReadAllBytes(Policy));
        Assert.Equal("{}", File.ReadAllText(Settings));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Policy));
        Assert.Empty(Stages);
        Assert.Throws<ObjectDisposedException>(() => file.Json);
        Assert.Throws<ObjectDisposedException>(() => file.Verify());
        Assert.Throws<ObjectDisposedException>(() => file.Save(Original, () => { }, Token));
    }

    [Theory]
    [InlineData("mcp.json")]
    [InlineData("settings.json")]
    public void MalformedInputAndOversizedFilesAreRejectedWithoutLeakingDiagnostics(string name)
    {
        var path = Path.Join(_profile.Home, name);
        var limit = name == "mcp.json" ? 256 * 1024 : 1024 * 1024;
        byte[][] malformed =
        [
            [],
            [.."{\"private-fixture\":\""u8, 0xff, .."\"}"u8],
            Encoding.UTF8.GetBytes("""{"private-fixture":false,"private-fixture":true}"""),
            Encoding.UTF8.GetBytes("{private-fixture"),
            Encoding.UTF8.GetBytes("{}".PadRight(limit + 1)),
            [..Encoding.UTF8.Preamble, ..Encoding.UTF8.GetBytes("{}".PadRight(limit - 2))]
        ];
        foreach (var bytes in malformed)
        {
            File.WriteAllBytes(path, bytes);
            var error = Assert.Throws<IOException>(() => McpPolicyFile.Open(_profile, Token));
            Assert.DoesNotContain("private-fixture", error.ToString());
            Assert.Null(error.InnerException);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        Assert.False(File.Exists(Writer));
        Assert.Empty(Stages);
    }

    [Fact]
    public void InvalidProposalsFailBeforeTakingTheSettingsLock()
    {
        File.WriteAllText(Policy, Original, new UTF8Encoding(true, true));
        string[] invalid =
        [
            " ", "\ufeff{}", "{private-fixture", "{\"enabled\":true,\"enabled\":true}",
            Updated.PadRight(256 * 1024 - 2), "{\"private-fixture\":\"\ud800\"}",
            """{"mcp_servers":{"x":{"command":"never-run","tools":{"selected":null}}}}"""
        ];
        foreach (var text in invalid)
        {
            using var file = McpPolicyFile.Open(_profile, Token);
            var called = false;
            var error = Assert.Throws<IOException>(() => file.Save(text, () => called = true, Token));
            Assert.DoesNotContain("private-fixture", error.ToString());
            Assert.False(called);
            Assert.False(File.Exists(Writer));
            Assert.Equal(Original, File.ReadAllText(Policy));
            Assert.Throws<ObjectDisposedException>(() => file.Verify());
        }
    }

    [Fact]
    public void CancellationBeforeApprovalOrAtFinalCheckDoesNotPublish()
    {
        using var during = new CancellationTokenSource();
        using var file = Review();
        Assert.ThrowsAny<OperationCanceledException>(() => file.Save(Updated, during.Cancel, during.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => McpPolicyFile.Open(_profile, during.Token));
        using var next = McpPolicyFile.Open(_profile, Token);
        Assert.ThrowsAny<OperationCanceledException>(() => next.Save(Updated, () => { }, during.Token));
        Assert.Throws<ObjectDisposedException>(() => next.Verify());
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public void SnapshotLifetimeRevocationPreventsPublicationWithIndependentSaveToken()
    {
        using var lifetime = new CancellationTokenSource();
        File.WriteAllText(Policy, Original);
        using var file = McpPolicyFile.Open(_profile, lifetime.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => file.Save(Updated, lifetime.Cancel, Token));
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Empty(Stages);
    }

    [Fact]
    public void RefusedCheckDoesNotExposeRawDetailsOrAllowASecondAttempt()
    {
        using var file = Review();
        var error = Assert.Throws<IOException>(() => file.Save(Updated, () =>
            throw new InvalidOperationException("private-fixture"), Token));
        Assert.DoesNotContain("private-fixture", error.ToString());
        Assert.Equal(Original, File.ReadAllText(Policy));
        Assert.Throws<ObjectDisposedException>(() => file.Save(Updated, () => { }, Token));
        Assert.Empty(Stages);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
