using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Tools;

namespace Hermes.SkillHub.Tests;

public sealed partial class OfficialSkillHubTests : IDisposable
{
    private sealed class OfflineHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    private const string Index = "https://hermes-assets.nousresearch.com/api/skills-index.json";
    private const string Mirror = "https://hermes-agent.nousresearch.com/docs/api/skills-index.json";
    private const string Repo = "NousResearch/hermes-agent";
    private const string Api = "https://api.github.com/repos/" + Repo;
    private const string Head = Api + "/git/ref/heads/main";
    private const string Revision = "aaca91a4ee24679a44abb5c46ade0c5d233849bc";
    private const string Name = "one-three-one-rule";
    private const string Category = "communication";
    private const string Id = "official/" + Category + "/" + Name;
    private const string Folder = "optional-skills/" + Category + "/" + Name;
    private const string List = Api + "/contents/" + Folder;
    private const string Root = List + "?ref=" + Revision;
    private const string Raw = "https://raw.githubusercontent.com/" + Repo + "/" + Revision + "/" + Folder + "/";
    private static readonly string Guide = SkillCatalog.Template(Name, "Make concise proposals.", "Outline three options and pick one.");

    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-hub-tests-");
    private readonly List<string> _requests = [];
    private readonly Dictionary<string, byte[]> _files = new() { ["SKILL.md"] = Encoding.UTF8.GetBytes(Guide) };
    private Func<string, CancellationToken, Task<HttpResponseMessage>>? _send;
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private string Cache => Path.Join(_home.FullName, "skillhub-catalog.json");
    private string Skills => Path.Join(_home.FullName, "skills");
    private SkillCatalog Catalog => new(_home.FullName);

    private OfficialSkillHub Open(bool cache = false) => new(Catalog, new OfflineHandler((request, token) =>
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.Null(request.Headers.Referrer);
        Assert.Null(request.Content);
        var url = request.RequestUri!.AbsoluteUri;
        _requests.Add(url);
        return _send == null ? Repository(url) : _send(url, token);
    }), cache ? _home.FullName : null);

    private static Task<HttpResponseMessage> Json(object payload) =>
        Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") });

    private static Task<HttpResponseMessage> Bytes(byte[] data) =>
        Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(data) });

    private static Task<HttpResponseMessage> Failure(HttpStatusCode code) => Task.FromResult(new HttpResponseMessage(code));

    private static string Hash(byte[] bytes) =>
        Convert.ToHexStringLower(SHA1.HashData([.. Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"), .. bytes]));

    private Task<HttpResponseMessage> Repository(string url, string folder = Folder)
    {
        if (url == Head)
            return Json(new { @ref = "refs/heads/main", @object = new { type = "commit", sha = Revision } });
        var raw = "https://raw.githubusercontent.com/" + Repo + "/" + Revision + "/" + folder + "/";
        if (url.StartsWith(raw, StringComparison.Ordinal))
            return Bytes(_files[url[raw.Length..]]);
        var list = Api + "/contents/" + folder;
        Assert.StartsWith(list, url);
        Assert.EndsWith("?ref=" + Revision, url);
        var directory = url[list.Length..url.IndexOf('?')].TrimStart('/');
        var prefix = directory.Length == 0 ? "" : directory + "/";
        var listing = _files.Keys.Where(path => path.StartsWith(prefix, StringComparison.Ordinal))
            .Select(path => path[prefix.Length..].Split('/')[0]).Distinct().Select(name =>
            {
                var file = _files.TryGetValue(prefix + name, out var data);
                return new
                {
                    name, path = folder + "/" + prefix + name, type = file ? "file" : "dir",
                    sha = file ? Hash(data!) : Revision, size = data?.Length ?? 0,
                    download_url = "https://untrusted.invalid/ignore"
                };
            });
        return Json(listing);
    }

    private static object Entry(string name = Name, string category = Category) => new
    {
        name, identifier = $"official/{category}/{name}", source = "official", repo = Repo,
        path = $"optional-skills/{category}/{name}", description = "Make concise proposals.", tags = new[] { "decisions" }
    };

    private static Task<bool> Accept(HubPreview _, CancellationToken token) => Task.FromResult(true);

    public void Dispose() => _home.Delete(true);

    [Fact]
    public void EmbeddedOfficialMetadataIsSearchableWithoutHttpOrProfileWrites()
    {
        using var hub = Open();
        var rows = hub.Search();
        Assert.Equal(142, rows.Count);
        Assert.Equal(rows.Count, rows.Select(row => row.Identifier).Distinct().Count());
        Assert.Equal(4, rows.Count(row => !row.CanPreview));
        var skill = Assert.Single(hub.Search(Name, "COMMUNICATION"));
        Assert.Equal(Id, skill.Identifier);
        Assert.Contains("decision", skill.Description);
        Assert.Contains("proposals", skill.Tags);
        Assert.True(skill.CanPreview);
        Assert.False(skill.Installed);
        Assert.Null(skill.UnavailableReason);
        Assert.Contains(hub.Search("trade-offs"), item => item.Identifier == Id);
        Assert.Empty(hub.Search(Name, "creative"));
        Assert.Empty(_requests);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task PreviewPinsAllDownloadsToOneOfficialCommitAndDoesNotInstall()
    {
        using var hub = Open();
        _files["references/workflow.md"] = "Example"u8.ToArray();
        var preview = await hub.PreviewAsync(Id, TestToken);
        Assert.Equal(Revision, preview.Revision);
        Assert.NotEqual(OfficialSkillHub.CatalogRevision, preview.Revision);
        Assert.Equal("https://github.com/" + Repo + "/tree/" + Revision + "/" + Folder, preview.SourceUrl);
        Assert.Equal(Path.Join(Skills, Category, Name), preview.DestinationPath);
        Assert.Equal(Id, preview.Skill.Identifier);
        Assert.Contains(preview.SourceUrl, preview.Overview);
        Assert.Equal(Guide, preview.Files[0].Content);
        Assert.Equal(Encoding.UTF8.GetByteCount(Guide) + 7, preview.TotalBytes);
        Assert.Equal(new[] { Head, Root, List + "/references?ref=" + Revision, Raw + "SKILL.md", Raw + "references/workflow.md" },
            _requests);
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task InstallUsesExactlyTheApprovedFilesAndDoesNotExecuteDownloadedScripts()
    {
        using var hub = Open();
        var sentinel = Path.Join(_home.FullName, "unexpected");
        var script = $"#!/bin/sh\nprintf test > '{sentinel}'\n";
        _files["scripts/setup.sh"] = Encoding.UTF8.GetBytes(script);
        _files["references/guide.md"] = [.. Encoding.UTF8.Preamble, .. "Review\r\n"u8];
        var preview = await hub.PreviewAsync(Name, TestToken);
        Assert.Contains("Scripts", preview.Overview);
        Assert.False(File.Exists(sentinel));
        var count = _requests.Count;
        _send = (_, _) => throw new InvalidOperationException("Never fetch again when installing.");
        _files["SKILL.md"] = "Different bytes on the server"u8.ToArray();
        var approvals = 0;
        var installed = await hub.InstallAsync(preview, (same, _) =>
        {
            approvals++;
            Assert.Same(preview, same);
            Assert.False(Directory.Exists(Skills));
            Assert.Contains(preview.Files, file => file.RelativePath == "scripts/setup.sh" && file.Content == script);
            return Task.FromResult(true);
        }, TestToken);
        Assert.True(installed);
        Assert.Equal(1, approvals);
        Assert.Equal(count, _requests.Count);
        Assert.Equal(Guide, Catalog.Read(Name));
        Assert.Equal(script, Catalog.Read(Name, "scripts/setup.sh"));
        Assert.Equal(_files["references/guide.md"], File.ReadAllBytes(Path.Join(preview.DestinationPath, "references", "guide.md")));
        Assert.False(File.Exists(sentinel));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(Path.Join(preview.DestinationPath, "scripts", "setup.sh"));
            Assert.Equal((UnixFileMode)0, mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
        }
        var entry = Assert.Single(hub.Search(Name));
        Assert.True(entry.Installed);
        Assert.False(entry.CanPreview);
        await Assert.ThrowsAsync<InvalidOperationException>(() => hub.PreviewAsync(Name, TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => hub.InstallAsync(preview, Accept, TestToken));
    }

    [Fact]
    public async Task DenialDoesNotInstallAndRequiresAnotherPreviewToRetry()
    {
        using var hub = Open();
        var preview = await hub.PreviewAsync(Category + "/" + Name, TestToken);
        Assert.False(await hub.InstallAsync(preview, (_, _) => Task.FromResult(false), TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => hub.InstallAsync(preview, Accept, TestToken));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task PreviewCannotBeReusedByAnotherHubOrInstalledWithoutAnApprover()
    {
        using var original = Open();
        using var other = Open();
        var preview = await original.PreviewAsync(Id, TestToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.InstallAsync(preview, Accept, TestToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => original.InstallAsync(preview, null!, TestToken));
        original.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => original.InstallAsync(preview, Accept, TestToken));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task AnInterveningLocalEditCannotBeOverwrittenByAnApprovedInstall()
    {
        using var hub = Open();
        var preview = await hub.PreviewAsync(Id, TestToken);
        var local = SkillCatalog.Template(Name, "Existing guide.", "Preserve my edit.");
        await Assert.ThrowsAsync<IOException>(() => hub.InstallAsync(preview, async (_, token) =>
        {
            await Catalog.SaveAsync(Name, local, Category, token);
            return true;
        }, TestToken));
        Assert.Equal(local, Catalog.Read(Name));
    }

    [Fact]
    public async Task CancellingInsideTheApprovalDialogPreventsTheWrite()
    {
        using var hub = Open();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var preview = await hub.PreviewAsync(Id, TestToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hub.InstallAsync(preview, (_, _) =>
        {
            stop.Cancel();
            return Task.FromResult(true);
        }, stop.Token));
        Assert.Empty(_home.EnumerateFileSystemInfos());
    }
}
