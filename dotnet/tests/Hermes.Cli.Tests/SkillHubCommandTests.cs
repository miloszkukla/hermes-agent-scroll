using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hermes.SkillHub;
using Hermes.Tools;

namespace Hermes.Cli.Tests;

public sealed class SkillHubCommandTests
{
    private const string Name = "one-three-one-rule";
    private const string Identifier = "official/communication/" + Name;
    private const string Folder = "optional-skills/communication/" + Name;
    private const string Repository = "NousResearch/hermes-agent";
    private const string RefUrl = "https://api.github.com/repos/" + Repository + "/git/ref/heads/main";
    private const string CatalogUrl = "https://hermes-assets.nousresearch.com/api/skills-index.json";
    private const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherCommit = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly string Guide = SkillCatalog.Template(Name, "Read a plan.", "List open questions.");

    private sealed class Transport(List<string> urls, string commit) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            string url = request.RequestUri!.AbsoluteUri;
            urls.Add(url);
            HttpContent body;
            if (url == CatalogUrl)
                body = JsonContent.Create(new
                {
                    skills = new[] { new
                    {
                        source = "official", identifier = Identifier, repo = Repository, path = Folder,
                        name = Name, description = "Read a plan.", tags = new[] { "local-fixture" }
                    } }
                });
            else if (url == RefUrl)
                body = JsonContent.Create(new { @ref = "refs/heads/main", @object = new { type = "commit", sha = commit } });
            else if (url == $"https://api.github.com/repos/{Repository}/contents/{Folder}?ref={commit}")
                body = JsonContent.Create(new[] { new
                {
                    type = "file", name = "SKILL.md", path = Folder + "/SKILL.md", size = Encoding.UTF8.GetByteCount(Guide),
                    sha = "304932830b05eb75b28150e292d0ad137f31c777"
                } });
            else
            {
                Assert.Equal($"https://raw.githubusercontent.com/{Repository}/{commit}/{Folder}/SKILL.md", url);
                body = new StringContent(Guide, Encoding.UTF8, "text/markdown");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }

    private static async Task<CliResult> RunAsync(CliFixture fixture, List<string> urls, string[] arguments,
        string? input = null, string revision = Commit)
    {
        using var source = new StringReader(input ?? "");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var app = new CliApplication(source, output, diagnostics, input != null, fixture.CreateProvider)
        {
            CreateSkillHub = (skills, home) => new OfficialSkillHub(skills, new Transport(urls, revision), home)
        };
        int code = await app.RunAsync(["--home", fixture.Root, "skills", .. arguments], fixture.Token);
        return new CliResult(code, output.ToString(), diagnostics.ToString());
    }

    [Fact]
    public async Task BrowsingUsesTheOfflineCatalogUntilExplicitRefreshAndCachesOnlyInThisProfile()
    {
        using var f = new CliFixture();
        List<string> urls = [];
        var search = await RunAsync(f, urls, ["search", Name, "--category", "communication", "--json"]);
        Assert.True(search.Code == 0, search.Error);
        Assert.Equal(Identifier, search.Json[0].GetProperty("identifier").GetString());
        var page = await RunAsync(f, urls, ["browse", "--page", "2", "--size", "3", "--json"]);
        Assert.Equal(3, page.Json.GetArrayLength());
        Assert.Equal(2, (await RunAsync(f, urls, ["hub", "--size", "0"])).Code);
        Assert.Equal(2, (await RunAsync(f, urls, ["browse", "--source", "external"])).Code);
        Assert.Empty(urls);
        var refresh = await RunAsync(f, urls, ["refresh", "--json"]);
        Assert.True(refresh.Code == 0, refresh.Error);
        Assert.Equal(1, refresh.Json.GetProperty("count").GetInt32());
        var cached = await RunAsync(f, urls, ["search", "local-fixture", "--json"]);
        Assert.Equal(Identifier, Assert.Single(cached.Json.EnumerateArray()).GetProperty("identifier").GetString());
        var fresh = await RunAsync(f, urls, ["search", "local-fixture", "-p", "other", "--json"]);
        Assert.Empty(fresh.Json.EnumerateArray());
        Assert.Equal(CatalogUrl, Assert.Single(urls));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task NoninteractiveInstallBindsTheExactInspectedRevision()
    {
        using var f = new CliFixture();
        List<string> urls = [];
        var inspect = await RunAsync(f, urls, ["inspect", Identifier, "--json"]);
        Assert.True(inspect.Code == 0, inspect.Error);
        Assert.False(inspect.Json.GetProperty("applied").GetBoolean());
        Assert.Equal(Commit, inspect.Json.GetProperty("revision").GetString());
        Assert.Contains("List open questions.", inspect.Json.GetProperty("files")[0].GetProperty("content").GetString());
        Assert.Equal(3, urls.Count);
        string destination = inspect.Json.GetProperty("destinationPath").GetString()!;
        Assert.False(Directory.Exists(destination));

        var preview = await RunAsync(f, urls, ["install", Identifier, "--json"]);
        Assert.False(preview.Json.GetProperty("applied").GetBoolean());
        Assert.Equal(6, urls.Count);
        Assert.Equal(2, (await RunAsync(f, urls, ["install", Identifier, "--apply"])).Code);
        Assert.Equal(2, (await RunAsync(f, urls, ["install", Identifier, "--yes"])).Code);
        Assert.Equal(2, (await RunAsync(f, urls, ["preview", Identifier, "--apply"])).Code);
        Assert.Equal(6, urls.Count);
        string[] install = ["install", Identifier, "--apply", "--revision", Commit, "--json"];
        var changed = await RunAsync(f, urls, install, revision: OtherCommit);
        Assert.Equal(1, changed.Code);
        Assert.Contains("changed", changed.Error);
        Assert.False(Directory.Exists(destination));

        urls.Clear();
        var result = await RunAsync(f, urls, install);
        Assert.True(result.Code == 0, result.Error);
        Assert.True(result.Json.GetProperty("applied").GetBoolean());
        Assert.Equal(3, urls.Count);
        Assert.Equal(Guide, await File.ReadAllTextAsync(Path.Combine(destination, "SKILL.md"), f.Token));
        Assert.Contains("List open questions.", (await f.Ok("skills", "show", Name)).Out);
        var listed = await RunAsync(f, urls, ["search", Name, "--json"]);
        Assert.True(listed.Json[0].GetProperty("installed").GetBoolean());
        Assert.Equal(3, urls.Count);
    }

    [Fact]
    public async Task InteractiveReviewShowsTheFilesBeforeConfirmationAndUsesTheReviewedArchive()
    {
        using var f = new CliFixture();
        List<string> urls = [];
        var decline = await RunAsync(f, urls, ["install", Identifier], "n\n");
        Assert.True(decline.Code == 0, decline.Error);
        Assert.Contains("List open questions.", decline.Error);
        Assert.Contains("[y/N]", decline.Error);
        Assert.Contains("cancelled", decline.Out);
        Assert.DoesNotContain(Name, (await f.Ok("skills", "list")).Out);
        var accepted = await RunAsync(f, urls, ["install", Identifier], "yes\n");
        Assert.True(accepted.Code == 0, accepted.Error);
        Assert.Contains("Installed", accepted.Out);
        Assert.Contains("List open questions.", (await f.Ok("skills", "show", Name)).Out);
        Assert.Equal(6, urls.Count);
    }
}
