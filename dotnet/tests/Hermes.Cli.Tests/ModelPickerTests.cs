using Hermes.Gateway.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Hermes.Cli.Tests;

public sealed class ModelPickerTests
{
    [Fact]
    public async Task InteractiveSetupDiscoversCustomRouteAndPromptsOnlyOnTerminal()
    {
        using var f = new CliFixture();
        int calls = 0;
        await using var catalog = await TestGateway.StartAsync(app =>
            app.MapGet("/v1/models", (HttpContext context) =>
            {
                Interlocked.Increment(ref calls);
                Assert.False(context.Request.Headers.ContainsKey("Authorization"));
                return new { data = new[] { new { id = "zeta" }, new { id = "alpha" }, new { id = "control\u001b[0m" } } };
            }));
        string url = new Uri(catalog.BaseUrl, "v1").AbsoluteUri;
        f.Profile.Save(f.Profile.Load() with { KeyVariable = "HERMES_CLI_TEST_ABSENT_KEY" });
        var setup = await f.RunWith($"custom\n{url}\n2\n", true, "setup");
        Assert.True(setup.Code == 0, setup.Error);
        Assert.Contains("alpha", setup.Error);
        Assert.DoesNotContain("control", setup.Error);
        Assert.Equal(1, calls);
        var saved = f.Profile.Load();
        Assert.Equal("zeta", saved.Model);
        Assert.Equal(url, saved.BaseUrl);
        Assert.Empty(saved.KeyVariable);
        Assert.Equal("profile-private", saved.Instructions);
        Assert.Empty(f.Requests);

        Assert.Equal(2, (await f.RunWith("1\n", false, "model", "pick")).Code);
        Assert.Equal(2, (await f.RunWith("1\n", true, "model", "pick", "--json")).Code);
        await f.Ok("setup", "--provider", "custom", "--base-url", url, "--model", "scripted");
        Assert.Equal("scripted", (await f.Ok("model")).Out.Trim());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task PickerCanFilterPageCancelAndAcceptLiteralIds()
    {
        using var f = new CliFixture();
        await using var catalog = await TestGateway.StartAsync(app =>
            app.MapGet("/v1/models", () => new
            {
                data = Enumerable.Range(1, 25).Select(n => new { id = $"route/{n:00}" }).ToArray()
            }));
        string url = new Uri(catalog.BaseUrl, "v1").AbsoluteUri;
        string[] setup = ["setup", "--interactive", "--base-url", url];
        var original = f.Profile.Load();
        foreach (string cancel in new[] { "q\n", "", "\n" })
        {
            var result = await f.RunWith(cancel, true, setup);
            Assert.Equal(0, result.Code);
            Assert.Equal(original.BaseUrl, f.Profile.Load().BaseUrl);
            Assert.Equal(original.Model, f.Profile.Load().Model);
        }

        var pick = await f.RunWith("n\np\n/none\n/ROUTE/2\n99\n3\n", true, setup);
        Assert.True(pick.Code == 0, pick.Error);
        Assert.Contains("13–24", pick.Error);
        Assert.Contains("No matches", pick.Error);
        Assert.Contains("Choose a listed number", pick.Error);
        Assert.Equal("route/22", f.Profile.Load().Model);

        var exact = await f.RunWith("=123\n", true, "model", "pick");
        Assert.True(exact.Code == 0, exact.Error);
        Assert.Equal("123", exact.Out.Trim());
        Assert.Equal("123", f.Profile.Load().Model);
    }

    [Fact]
    public async Task SlashSelectionOnlyChangesTheActiveConversation()
    {
        using var f = new CliFixture();
        await using var catalog = await TestGateway.StartAsync(app =>
            app.MapGet("/v1/models", () => new { data = new[] { new { id = "temporary" } } }));
        f.Profile.Save(f.Profile.Load() with { BaseUrl = new Uri(catalog.BaseUrl, "v1").AbsoluteUri });
        var chat = await f.RunWith("hello\n/model pick\n1\nagain\n/quit\n", true, "chat");
        Assert.True(chat.Code == 0, chat.Error);
        Assert.Equal(["stored-model", "temporary"], f.Requests.Select(r => r.Options.Model));
        Assert.Equal("stored-model", f.Profile.Load().Model);
    }

    [Fact]
    public async Task UnavailableCatalogAllowsManualEntryWithoutPrintingServerBody()
    {
        using var f = new CliFixture();
        await using var catalog = await TestGateway.StartAsync(app =>
            app.MapGet("/v1/models", () => Results.Text("private server value", statusCode: 404)));
        string url = new Uri(catalog.BaseUrl, "v1").AbsoluteUri;
        var manual = await f.RunWith("local-model\n", true, "model", "pick", "--base-url", url);
        Assert.True(manual.Code == 0, manual.Error);
        Assert.Contains("manually", manual.Error);
        Assert.DoesNotContain("private server value", manual.Error);
        Assert.Equal("local-model", f.Profile.Load().Model);
        Assert.Equal(url, f.Profile.Load().BaseUrl);
    }
}
