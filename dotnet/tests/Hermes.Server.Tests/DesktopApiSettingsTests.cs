using System.Text.Json;
using Hermes.Application;
using Hermes.Routines;
using Microsoft.Data.Sqlite;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class DesktopApiSettingsTests
{
    private static WebhookRoute Route => new("review", "github", "TEST_HOOK_ENV", "Review {event_type} · {repository.name}", ["push"]);

    [Fact]
    public async Task SettingsAreExplicitPrivateAndIndependentOfOtherProfiles()
    {
        await using var fixture = new ApiFixture();
        string path = Path.Join(fixture.Host.Profile.Home, "desktop-api.json");
        await using var api = new DesktopApi(fixture.Host, _ => throw new InvalidOperationException("Environment read."));
        Assert.False(api.IsRunning);
        Assert.Null(api.Address);
        Assert.True(api.Completion.IsCompletedSuccessfully);
        Assert.Equal(8642, api.Settings.Port);
        Assert.Equal("API_SERVER_KEY", api.Settings.KeyEnv);
        Assert.Empty(api.Settings.Routes);
        Assert.Equal(0, api.CountApiJobs());
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(Path.Join(fixture.Host.Profile.Home, "api-routines.db")));

        var route = Route;
        api.Validate(api.Settings with { Routes = [route] });
        Assert.False(File.Exists(path));
        api.Create(route);
        Assert.False(Assert.Single(api.Settings.Routes).Enabled);
        route.Events![0] = "changed";
        Assert.Equal(["push"], Assert.Single(api.Settings.Routes).Events!);
        var exposed = api.Settings.Routes[0];
        exposed.Events![0] = "changed";
        Assert.Equal(["push"], api.Settings.Routes[0].Events!);

        api.Update(Route with { Prompt = "Status {build.status}", RateLimit = 12 });
        api.SetEnabled("review", true);
        api.Save(api.Settings with { Port = 9999, KeyEnv = "LOCAL_API_ENV" });
        Assert.False(api.IsRunning);
        Assert.Empty(fixture.Provider.Calls);
        Assert.True(File.Exists(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        var json = File.ReadAllText(path);
        Assert.Contains("LOCAL_API_ENV", json);
        Assert.Contains("TEST_HOOK_ENV", json);
        Assert.DoesNotContain("profile-private", json);
        Assert.DoesNotContain(Key, json);
        Assert.DoesNotContain(WebhookFixture.Secret, json);

        await using var reopened = new DesktopApi(fixture.Host);
        Assert.False(reopened.IsRunning);
        var saved = Assert.Single(reopened.Settings.Routes);
        Assert.True(saved.Enabled);
        Assert.Equal(12, saved.RateLimit);
        Assert.Equal("Status {build.status}", saved.Prompt);
        Assert.Equal(9999, reopened.Settings.Port);
        Assert.Equal("LOCAL_API_ENV", reopened.Settings.KeyEnv);
        using var other = new AgentHost(new Profile(fixture.Host.Profile.Root, "second"));
        await using var isolated = new DesktopApi(other);
        Assert.Empty(isolated.Settings.Routes);
        Assert.Equal(8642, isolated.Settings.Port);
        reopened.SetEnabled("review", false);
        Assert.False(reopened.Settings.Routes[0].Enabled);
        reopened.Delete("review");
        Assert.Empty(reopened.Settings.Routes);
        Assert.Throws<KeyNotFoundException>(() => reopened.Delete("review"));
        Assert.Throws<KeyNotFoundException>(() => reopened.Update(Route));
        Assert.Throws<KeyNotFoundException>(() => reopened.SetEnabled("review", false));
        Assert.Throws<InvalidOperationException>(() => api.Create(Route with { Name = "other", SecretEnv = "OTHER_HOOK" }));
        Assert.Empty(api.Reload().Routes);
    }

    [Fact]
    public async Task RouteEditorRejectsInvalidOrSecretBearingFieldsBeforeWriting()
    {
        await using var fixture = new ApiFixture();
        await using var api = new DesktopApi(fixture.Host);
        string file = Path.Join(fixture.Host.Profile.Home, "desktop-api.json");
        api.Create(Route);
        string original = File.ReadAllText(file);
        foreach (var route in new[]
        {
            Route with { Name = "../path" }, Route with { Name = "trailing\n" }, Route with { Signature = "none" },
            Route with { SecretEnv = "api_server_key" }, Route with { SecretEnv = "X=literal" },
            Route with { SecretEnv = "ghp_abcdefghijklmnopqrstuvwxyz" }, Route with { RateLimit = 0 },
            Route with { RateLimit = 301 }, Route with { MaxBodyBytes = 0 }, Route with { MaxBodyBytes = 1048577 },
            Route with { TimeoutSeconds = 0 }, Route with { TimeoutSeconds = 301 }, Route with { Prompt = "bad\0text" },
            Route with { Prompt = new string('p', 4097) }, Route with { Events = [""] },
            Route with { Events = [null!] }, Route with { Events = ["bad\nline"] },
            Route with { Events = Enumerable.Repeat("x", 129).ToArray() },
            Route with { Prompt = "Authorization: Bearer private-value" }
        })
        {
            var failure = Assert.ThrowsAny<ArgumentException>(() => api.Save(api.Settings with { Routes = [route] }));
            Assert.DoesNotContain("private-value", failure.ToString());
        }
        Assert.Throws<ArgumentException>(() => api.Create(Route));
        Assert.Throws<ArgumentException>(() => api.Create(Route with { Name = "other", SecretEnv = "test_hook_env" }));
        Assert.Throws<ArgumentException>(() => api.Save(api.Settings with { KeyEnv = "TEST_HOOK_ENV" }));
        Assert.Throws<ArgumentException>(() => api.Save(api.Settings with { KeyEnv = "not valid" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => api.Save(api.Settings with { Port = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => api.Save(api.Settings with { Port = 65536 }));
        var routes = Enumerable.Range(1, 65).Select(index =>
            new WebhookRoute("route" + index, "generic", "ENV" + index, new string('a', 4096))).ToArray();
        Assert.Throws<ArgumentException>(() => api.Save(api.Settings with { Routes = routes }));
        Assert.Throws<ArgumentException>(() => api.Save(api.Settings with { Routes = routes[..20] }));
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Equal("review", Assert.Single(api.Settings.Routes).Name);
        Assert.Empty(fixture.Provider.Calls);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"port":8642,"keyEnv":"NAME","routes":[],"secret":"private-value"}""")]
    [InlineData("""{"port":8642,"port":8642,"keyEnv":"NAME","routes":[]}""")]
    [InlineData("""{"port":8642,"routes":[]}""")]
    [InlineData("""{"port":8642,"keyEnv":"NAME","routes":[null]}""")]
    [InlineData("""{"port":8642,"keyEnv":"NAME","routes":[{"name":"hook","signature":"none","secretEnv":"SECRET"}]}""")]
    public async Task DamagedSettingsDoNotBreakConstructionOrGetOverwritten(string json)
    {
        await using var fixture = new ApiFixture();
        string path = Path.Join(fixture.Host.Profile.Home, "desktop-api.json");
        File.WriteAllText(path, json);
        await using var api = new DesktopApi(fixture.Host);
        Assert.False(api.IsRunning);
        Assert.Throws<InvalidDataException>(() => _ = api.Settings);
        Assert.Throws<InvalidDataException>(() => api.Save(DesktopApiSettings.Default));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => api.StartAsync(Token));
        Assert.DoesNotContain("private-value", error.ToString());
        Assert.Equal(json, File.ReadAllText(path));
        File.Delete(path);
        Assert.Empty(api.Reload().Routes);
        Assert.False(api.IsRunning);
        Assert.Empty(fixture.Provider.Calls);
    }

    [Fact]
    public async Task LinkedSettingsAndLocksAreNeverFollowed()
    {
        if (OperatingSystem.IsWindows())
            return;
        await using var fixture = new ApiFixture();
        string path = Path.Join(fixture.Host.Profile.Home, "desktop-api.json");
        string target = Path.Join(fixture.Host.Profile.Root, "outside.json");
        File.WriteAllText(target, "untouched");
        File.CreateSymbolicLink(path, target);
        await using var api = new DesktopApi(fixture.Host);
        Assert.Throws<UnauthorizedAccessException>(() => api.Reload());
        Assert.Throws<UnauthorizedAccessException>(() => api.Save(DesktopApiSettings.Default));
        File.Delete(path);
        File.Delete(Path.ChangeExtension(path, ".lock"));
        File.CreateSymbolicLink(Path.ChangeExtension(path, ".lock"), target);
        Assert.Throws<UnauthorizedAccessException>(() => api.Save(DesktopApiSettings.Default));
        Assert.Equal("untouched", File.ReadAllText(target));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("github", "push", true)]
    [InlineData("gitlab", "push", true)]
    [InlineData("generic", "issue", false)]
    [InlineData("svix", "issue", false)]
    [InlineData("standard", "issue", false)]
    [InlineData("linear", "issue", false)]
    public void PreviewHonorsOnlySupportedEventHeadersAndNeverExpandsThePayloadTwice(
        string signature, string expected, bool accepted)
    {
        const string body = """{"type":"default","event_type":"issue","repository":{"name":"Project {event_type}"}}""";
        var route = Route with { Signature = signature };
        var preview = DesktopApi.Preview(route, body, "push");
        Assert.Equal(expected, preview.EventType);
        Assert.Equal(accepted, preview.Accepted);
        Assert.Equal(accepted ? "Review push · Project {event_type}" : "", preview.Prompt);
        Assert.Equal("unknown", DesktopApi.Preview(route, "{}").EventType);
        var raw = DesktopApi.Preview(route with { Prompt = "", Events = null }, body);
        Assert.Equal("Webhook event issue on route review\n\n" + body, raw.Prompt);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"type":"a","type":"b"}""")]
    [InlineData("""{"event_type":""}""")]
    [InlineData("""{"event_type":"a\nb"}""")]
    [InlineData("invalid-private-value")]
    public void PreviewRequiresOneStrictJsonObject(string json)
    {
        var error = Assert.Throws<ArgumentException>(() => DesktopApi.Preview(Route, json));
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Fact]
    public void PreviewEnforcesUtf8BodyAndRenderedPromptLimits()
    {
        var small = Route with { MaxBodyBytes = 10 };
        Assert.Throws<ArgumentException>(() => DesktopApi.Preview(small, """{"k":"🦊"}"""));
        Assert.Throws<ArgumentException>(() => DesktopApi.Preview(Route with { Prompt = "{text}{text}", Events = [] },
            JsonSerializer.Serialize(new { text = new string('a', 9000) })));
        Assert.Throws<ArgumentException>(() => DesktopApi.Preview(Route with { Prompt = "{text}", Events = [] },
            JsonSerializer.Serialize(new { text = "\0" })));
    }

    [Fact]
    public async Task JobPreviewNeverStartsAWorkerOrRecoversAnAbandonedAttempt()
    {
        await using var fixture = new ApiFixture();
        string path = Path.Join(fixture.Host.Profile.Home, "api-routines.db");
        await using var api = new DesktopApi(fixture.Host);
        Assert.Equal(0, api.CountApiJobs());
        Assert.False(File.Exists(path));
        var scheduler = new RoutineScheduler(path, (_, _) => throw new InvalidOperationException("No execution."));
        scheduler.Create(new("Paused", "Skip", "in 2h", Paused: true));
        var pending = scheduler.Create(new("Pending", "Wait", "in 2h"));
        Assert.Equal(1, api.CountApiJobs());
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE routines SET next_at = NULL WHERE id = $job;
                INSERT INTO routine_runs(id, routine_id, started_at, status, manual, missed_count)
                VALUES($id, $job, $start, 'Running', 0, 0)
                """;
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$job", pending.Id);
            command.Parameters.AddWithValue("$start", DateTimeOffset.UtcNow.UtcTicks);
            command.ExecuteNonQuery();
        }
        Assert.Equal(1, api.CountApiJobs());
        Assert.True(scheduler.Get(pending.Id)!.Running);
        Assert.False(api.IsRunning);
        Assert.Empty(fixture.Provider.Calls);
    }
}
