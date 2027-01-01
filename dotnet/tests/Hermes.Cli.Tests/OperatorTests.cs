using Hermes.Fixtures;
using Hermes.Portal;
using Hermes.Portal.Tests;

namespace Hermes.Cli.Tests;

public sealed class OperatorTests
{
    [Fact]
    public async Task SignedInModelListUsesOnlyInMemoryPortalCredentials()
    {
        using var fixture = new CliFixture();
        using var source = new StringReader("");
        using var output = new StringWriter();
        using var log = new StringWriter();
        var transport = Fixture.Models();
        var app = new CliApplication(source, output, log, true, fixture.CreateProvider,
            () => new NousPortal(Fixture.Login(), transport));
        var settings = fixture.Profile.Load();
        Assert.Equal(0, await app.RunAsync(["--home", fixture.Root, "models", "--portal"], fixture.Token));
        Assert.Contains("offline", output.ToString());
        Assert.Contains(Fixture.PublicCode, log.ToString());
        foreach (string secret in new[] { Fixture.PrivateCode, Fixture.Access, Fixture.Refresh })
            Assert.DoesNotContain(secret, output + log.ToString());
        Assert.Equal("Bearer " + Fixture.Access, Assert.Single(transport.Requests).Authorization);
        Assert.Equal(settings, fixture.Profile.Load());
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task PortalRequiresLocalInteractiveCommandsAndRejectsOverrides()
    {
        using var fixture = new CliFixture();
        Assert.Equal(2, (await fixture.Run("models", "--portal")).Code);
        Assert.Equal(2, (await fixture.RunWith("", true, "serve", "--portal")).Code);
        Assert.Equal(2, (await fixture.RunWith("", true, "models", "--portal", "--base-url", "https://other.invalid")).Code);
        Assert.Equal(2, (await fixture.RunWith("", true, "chat", "--portal", "--gateway")).Code);
        Assert.Equal(2, (await fixture.RunWith("", true, "models", "--portal", "--json")).Code);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task SshConfigurationRejectsEmbeddedCredentialsAndConflictingBackends()
    {
        using var fixture = new CliFixture();
        var result = await fixture.Run("config", "set", "ssh", """{"host":"example.test","user":"tom","password":"ignored"}""");
        Assert.Equal(2, result.Code);
        Assert.DoesNotContain("ignored", result.Error);
        Assert.Null(fixture.Profile.Load().Ssh);
        await fixture.Ok("config", "set", "ssh", """{"host":"example.test","user":"tom","port":2222,"remoteDirectory":"~/project"}""");
        Assert.Equal("tom", fixture.Profile.Load().Ssh!.User);
        Assert.Equal(2222, (await fixture.Ok("config", "get", "ssh", "--json")).Json.GetProperty("port").GetInt32());
        Assert.Equal(2, (await fixture.Run("config", "set", "docker-image", "alpine")).Code);
        Assert.Null(fixture.Profile.Load().Docker);
        await fixture.Ok("config", "unset", "ssh");
        Assert.Null(fixture.Profile.Load().Ssh);
    }

    [Fact]
    public async Task ExternalRoutineRequiresConfirmationAndPinsRecipientAcrossEdits()
    {
        using var fixture = new CliFixture();
        var channels = new Channels();
        async Task<CliResult> Command(params string[] args)
        {
            using var source = new StringReader("");
            using var output = new StringWriter();
            using var log = new StringWriter();
            var app = new CliApplication(source, output, log, false, fixture.CreateProvider, reports: channels);
            int code = await app.RunAsync(["--home", fixture.Root, "--json", "routines", .. args], fixture.Token);
            return new(code, output.ToString(), log.ToString());
        }

        Assert.DoesNotContain(channels.Recipient.Fingerprint, (await Command("destinations")).Out);
        string[] create = ["create", "--name", "Weekly", "--prompt", "News", "--schedule", "every 2h", "--deliver", "briefing"];
        Assert.Equal(2, (await Command(create)).Code);
        Assert.Empty((await Command("list")).Json.EnumerateArray());
        var result = await Command([.. create, "--yes"]);
        Assert.True(result.Code == 0, result.Error);
        string id = result.Json.GetProperty("id").GetString()!;
        Assert.Equal("briefing", result.Json.GetProperty("delivery").GetString());
        Assert.Equal(2, (await Command("run", id)).Code);
        Assert.Empty(channels.Sent);
        Assert.Equal(0, (await Command("run", id, "--yes")).Code);
        Assert.Equal("Hello λ", Assert.Single(channels.Sent));
        channels.Recipient = new("briefing", new string('b', 64));
        Assert.NotEqual(0, (await Command("update", id, "--name", "Edited", "--yes")).Code);
        Assert.NotEqual(0, (await Command("run", id, "--yes")).Code);
        Assert.Equal(0, (await Command("update", id, "--local-only")).Code);
        Assert.Equal(0, (await Command("run", id)).Code);
        Assert.Single(channels.Sent);
    }
}
