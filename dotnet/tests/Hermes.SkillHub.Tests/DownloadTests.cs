using System.Net;
using System.Text;
using Hermes.Tools;

namespace Hermes.SkillHub.Tests;

public sealed partial class OfficialSkillHubTests
{
    private sealed class StreamingBytes(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Theory]
    [InlineData("../skill")]
    [InlineData("official/../test")]
    [InlineData("official/communication/one-three-one-rule/../../")]
    [InlineData("official/communication/%2fone-three-one-rule")]
    [InlineData("https://other.invalid/repository")]
    [InlineData("thirdparty/name")]
    [InlineData("github/NousResearch/hermes-agent")]
    public async Task UnknownOrUnsafeIdentifiersNeverBecomeNetworkPaths(string id)
    {
        using var hub = Open();
        await Assert.ThrowsAsync<ArgumentException>(() => hub.PreviewAsync(id, TestToken));
        Assert.Empty(_requests);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(Head)]
    [InlineData(Root)]
    [InlineData(Raw + "SKILL.md")]
    public async Task NoNetworkStepFollowsARedirect(string target)
    {
        using var hub = Open();
        _send = (url, _) =>
        {
            if (url != target) return Repository(url);
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://untrusted.invalid/private");
            return Task.FromResult(response);
        };
        await Assert.ThrowsAsync<IOException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Equal(target, _requests.Last());
        Assert.DoesNotContain(_requests, value => value.Contains("untrusted"));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("refs/heads/other", "commit", Revision)]
    [InlineData("refs/heads/main", "tag", Revision)]
    [InlineData("refs/heads/main", "commit", "main")]
    [InlineData("refs/heads/main", "commit", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaax")]
    [InlineData("refs/heads/main", "commit", "../unsafe")]
    public async Task RepositoryHeadMustResolveToAConcreteCommit(string reference, string type, string sha)
    {
        using var hub = Open();
        _send = (_, _) => Json(new { @ref = reference, @object = new { type, sha } });
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Equal(Head, Assert.Single(_requests));
    }

    [Theory]
    [InlineData("symlink", "SKILL.md", Folder + "/SKILL.md", 100)]
    [InlineData("submodule", "SKILL.md", Folder + "/SKILL.md", 100)]
    [InlineData("file", "SKILL.md", "other/SKILL.md", 100)]
    [InlineData("file", "../SKILL.md", Folder + "/../SKILL.md", 100)]
    [InlineData("file", "%2e%2e", Folder + "/%2e%2e", 100)]
    [InlineData("file", ".env", Folder + "/.env", 100)]
    [InlineData("file", "SKILL.md", Folder + "/SKILL.md", 262145)]
    [InlineData("file", "SKILL.md", Folder + "/SKILL.md", -1)]
    public async Task ManifestEntriesMustBeWithinTheSelectedDirectoryAndBounds(string type, string name, string path, int size)
    {
        using var hub = Open();
        _send = (url, _) => url != Root ? Repository(url) : Json(new[] { new { type, name, path, size, sha = Revision } });
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Equal(new[] { Head, Root }, _requests);
    }

    [Theory]
    [InlineData(17, 262144)]
    [InlineData(129, 1)]
    public async Task ExcessiveAggregateSizesAndCountsFailBeforeBlobRequests(int count, int size)
    {
        using var hub = Open();
        _send = (url, _) => url != Root ? Repository(url) : Json(Enumerable.Range(0, count).Select(i =>
        {
            var name = i == 0 ? "SKILL.md" : "other" + i;
            return new { name, type = "file", path = Folder + "/" + name, size, sha = Revision };
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Equal(new[] { Head, Root }, _requests);
    }

    [Fact]
    public async Task DuplicateCaseVariantsAreRejectedBeforeAnyFileIsRead()
    {
        using var hub = Open();
        _files["skill.md"] = "duplicate"u8.ToArray();
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Equal(new[] { Head, Root }, _requests);
    }

    [Fact]
    public async Task DownloadIsBoundToTheManifestBlobIdAndFailsClosedOnChangedBytes()
    {
        using var hub = Open();
        Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", Hash("hello\n"u8.ToArray()));
        var fake = _files["SKILL.md"].ToArray();
        fake[^1] = (byte)'x';
        _send = (url, _) => url == Raw + "SKILL.md" ? Bytes(fake) : Repository(url);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Contains("Git revision", exception.Message);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task UnadvertisedExcessBodyBytesAreRejected()
    {
        using var hub = Open();
        _send = (url, _) => url != Raw + "SKILL.md" ? Repository(url) : Task.FromResult(new HttpResponseMessage
        {
            Content = new StreamContent(new StreamingBytes(new byte[_files["SKILL.md"].Length + 1]))
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Contains("download limit", error.Message);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task RemoteYamlMustBeBoundedBeforeConstructingItsDocument()
    {
        using var hub = Open();
        _files["README.md"] = "unused"u8.ToArray();
        foreach (var header in new[]
        {
            "text: " + new string('x', 16_384),
            "nested: " + new string('[', 33) + "0" + new string(']', 33),
            "first: &ref test\nsecond: *ref"
        })
        {
            _requests.Clear();
            _files["SKILL.md"] = Encoding.UTF8.GetBytes($"---\nname: {Name}\ndescription: Hello.\n{header}\n---\nBody.");
            await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
            Assert.Equal(new[] { Head, Root, Raw + "SKILL.md" }, _requests);
            Assert.Empty(_home.EnumerateFileSystemInfos());
        }
    }

    [Fact]
    public async Task ANewUpstreamPointerCannotRedirectInstallationToAThirdPartyRepository()
    {
        using var hub = Open();
        _files["SKILL.md"] = Encoding.UTF8.GetBytes("""
            ---
            name: one-three-one-rule
            description: Proxy skill.
            metadata:
              hermes:
                upstream:
                  repo: someone/external
                  path: custom/path
            ---
            Example.
            """);
        _files["README.md"] = "later"u8.ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Contains("external", error.Message);
        Assert.Equal(new[] { Head, Root, Raw + "SKILL.md" }, _requests);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("README.md", "password=unsafe-password")]
    [InlineData("references/guide.md", "hidden\u202etext")]
    [InlineData("scripts/example.sh", "api_key=unsafe-password")]
    [InlineData("references/SKILL.md", "A second skill")]
    public async Task NativePackageCheckerRejectsSensitiveHiddenAndNestedContent(string path, string content)
    {
        using var hub = Open();
        _files[path] = Encoding.UTF8.GetBytes(content);
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task WrongSkillNameInHeaderCannotOverrideTheCatalogSelection()
    {
        using var hub = Open();
        _files["SKILL.md"] = Encoding.UTF8.GetBytes(SkillCatalog.Template("different", "Other.", "Different guide."));
        await Assert.ThrowsAsync<ArgumentException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task NativeFolderPolicyAlsoAppliesToRemoteInstallScripts()
    {
        using var hub = Open();
        _files["install.sh"] = "echo test"u8.ToArray();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => hub.PreviewAsync(Id, TestToken));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task CancellationWhileDownloadingCannotLeaveAPartialInstallation()
    {
        using var hub = Open();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        _send = (url, token) =>
        {
            if (url == Raw + "SKILL.md") stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Repository(url);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hub.PreviewAsync(Id, stop.Token));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }
}
