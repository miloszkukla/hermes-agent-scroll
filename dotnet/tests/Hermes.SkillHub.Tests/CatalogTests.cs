using System.Net;
using System.Text;
using System.Text.Json;

namespace Hermes.SkillHub.Tests;

public sealed partial class OfficialSkillHubTests
{
    private static object Imported(string id, string name, string repo, string path) =>
        new { identifier = id, name, source = "official", repo, path, description = "Review these instructions." };

    [Fact]
    public async Task RefreshIncludesOnlyOfficialMetadataAndSearchDoesNotSendTermsOrCredentials()
    {
        using var hub = Open(cache: true);
        _send = (_, _) => Json(new
        {
            metadata = new { created = true },
            skills = new object[]
            {
                new { source = "github", name = "third-party", api_key = "private-token" },
                new { source = "clawhub", name = "external" },
                Entry("decisions-notes"),
                Entry("decisions"),
                Imported("official/creative/upstream", "upstream", "someone/external", "custom/path"),
                Imported("official/creative/mismatch", "mismatch", Repo, "optional-skills/devops/mismatch"),
                new { source = "official", identifier = "official/misc/secret", name = "secret", repo = Repo,
                    path = "optional-skills/misc/secret", description = "password=secret-value", raw = "private-extension" }
            }
        });
        Assert.Equal(5, await hub.RefreshAsync(TestToken));
        Assert.Equal("decisions", hub.Search("DECISIONS")[0].Name);
        Assert.Equal("decisions-notes", hub.Search("decisions")[1].Name);
        Assert.Single(hub.Search("decision", Category), row => row.Name == "decisions");
        Assert.Empty(hub.Search("third-party"));
        Assert.Equal(2, hub.Search(category: "creative").Count);
        foreach (var unavailable in hub.Search(category: "creative"))
        {
            Assert.False(unavailable.CanPreview);
            Assert.Contains("external", unavailable.UnavailableReason);
            await Assert.ThrowsAsync<InvalidOperationException>(() => hub.PreviewAsync(unavailable.Identifier, TestToken));
        }
        Assert.Equal(Index, Assert.Single(_requests));
        var stored = File.ReadAllText(Cache);
        foreach (var blocked in new[] { "private-token", "private-extension", "secret-value", "someone/external" })
            Assert.DoesNotContain(blocked, stored);

        using var reopened = Open(cache: true);
        Assert.Equal(5, reopened.Search().Count);
        Assert.False(Assert.Single(reopened.Search("upstream")).CanPreview);
        Assert.Single(_requests);
        using var inMemoryOnly = Open();
        Assert.Equal(142, inMemoryOnly.Search().Count);
    }

    [Fact]
    public async Task MirrorIsTriedOnlyForRefreshAndPreservesPreviousCatalogOnFailure()
    {
        using var hub = Open(cache: true);
        _send = (url, _) => url == Index ? Failure(HttpStatusCode.ServiceUnavailable)
            : Json(new { skills = new[] { Entry() } });
        Assert.Equal(1, await hub.RefreshAsync(TestToken));
        Assert.Equal(new[] { Index, Mirror }, _requests);
        var saved = File.ReadAllBytes(Cache);
        _send = (_, _) => Bytes("invalid index"u8.ToArray());
        await Assert.ThrowsAsync<IOException>(() => hub.RefreshAsync(TestToken));
        Assert.Equal(saved, File.ReadAllBytes(Cache));
        Assert.Equal(Id, Assert.Single(hub.Search()).Identifier);
        Assert.Equal(new[] { Index, Mirror, Index, Mirror }, _requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"skills":null}""")]
    [InlineData("""{"skills":[]}""")]
    [InlineData("""{"skills":[],"skills":[]}""")]
    [InlineData("""{"skills":[{"source":"github","name":"wrong"}]}""")]
    [InlineData("""{"skills":[{"source":"official","identifier":"official/../test","name":"test"}]}""")]
    [InlineData("""{"skills":[{"source":"official","identifier":"official/x/y","name":"not-y"}]}""")]
    [InlineData("""{"skills":[{"source":"official","identifier":"official/x/y","name":"y","name":"y"}]}""")]
    [InlineData("""{"skills":[{"source":"official","identifier":"official/x/%2f","name":"%2f"}]}""")]
    public async Task InvalidIndexesCannotReplaceTheOfflineCatalog(string body)
    {
        using var hub = Open(cache: true);
        _send = (_, _) => Bytes(Encoding.UTF8.GetBytes(body));
        await Assert.ThrowsAsync<IOException>(() => hub.RefreshAsync(TestToken));
        Assert.False(File.Exists(Cache));
        Assert.Equal(142, hub.Search().Count);
        Assert.Equal(new[] { Index, Mirror }, _requests);
    }

    [Fact]
    public async Task DuplicateIdentifiersCannotImpersonateAnOfficialEntry()
    {
        using var hub = Open();
        _send = (_, _) => Json(new { skills = new[] { Entry(), Entry() } });
        await Assert.ThrowsAsync<IOException>(() => hub.RefreshAsync(TestToken));
        Assert.Equal(142, hub.Search().Count);
    }

    [Fact]
    public void ExpiredOrDamagedCacheFallsBackWithoutBackgroundRequests()
    {
        File.WriteAllText(Cache, JsonSerializer.Serialize(new { skills = new[] { Entry() } }));
        File.SetLastWriteTimeUtc(Cache, DateTime.UtcNow.AddHours(-7));
        using var expired = Open(cache: true);
        Assert.Equal(142, expired.Search().Count);
        File.WriteAllText(Cache, "unreadable");
        using var damaged = Open(cache: true);
        Assert.Equal(142, damaged.Search().Count);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task CacheLinksAreNeverReadOrWritten()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Join(_home.FullName, "outside.json");
        var original = JsonSerializer.Serialize(new { skills = new[] { Entry() } });
        File.WriteAllText(target, original);
        File.CreateSymbolicLink(Cache, target);
        using var hub = Open(cache: true);
        Assert.Equal(142, hub.Search().Count);
        _send = (_, _) => Json(new { skills = new[] { Entry("different") } });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => hub.RefreshAsync(TestToken));
        Assert.Equal(original, File.ReadAllText(target));
        Assert.Equal(142, hub.Search().Count);
    }

    [Fact]
    public async Task RefreshRejectsUnboundedDownloadsWithoutReadingTheBody()
    {
        using var hub = Open();
        _send = (_, _) =>
        {
            var response = new HttpResponseMessage { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentLength = 100_000_000;
            return Task.FromResult(response);
        };
        await Assert.ThrowsAsync<IOException>(() => hub.RefreshAsync(TestToken));
        Assert.Equal(142, hub.Search().Count);
    }

    [Fact]
    public async Task CancellationDoesNotTriggerTheFallbackHostOrSaveAnything()
    {
        using var hub = Open(cache: true);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        _send = (_, token) =>
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Json(new { skills = new[] { Entry() } });
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hub.RefreshAsync(stop.Token));
        Assert.Equal(Index, Assert.Single(_requests));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }
}
