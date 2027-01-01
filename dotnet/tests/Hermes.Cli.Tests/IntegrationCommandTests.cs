using System.Diagnostics;
using System.Text.Json;
using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed class IntegrationCommandTests
{
    [Fact]
    public async Task SkillPackagesPreviewBothDirectionsWithoutWritingOrPrintingSourceFiles()
    {
        using var f = new CliFixture();
        string archive = Path.Combine(f.Workspace, "check-build.skill");
        await f.Ok("skills", "create", "check-build", "--description", "Build checks api_key=synthetic-secret", "Private guide body.");
        string[] export = ["skills", "export", "check-build", archive, "--json"];
        var preview = await f.Ok(export);
        Assert.False(File.Exists(archive));
        Assert.False(preview.Json.GetProperty("applied").GetBoolean());
        Assert.Equal("SKILL.md", preview.Json.GetProperty("files")[0].GetProperty("relativePath").GetString());
        Assert.DoesNotContain("Private guide body.", preview.Out);
        Assert.DoesNotContain("synthetic-secret", preview.Out);
        Assert.True((await f.Ok([.. export, "--apply"])).Json.GetProperty("applied").GetBoolean());
        Assert.True(File.Exists(archive));
        Assert.NotEqual(0, (await f.Run([.. export, "--apply"])).Code);

        string[] import = ["-p", "other", "skills", "import", archive, "--category", "checks", "--json"];
        var inbound = await f.Ok(import);
        Assert.False(inbound.Json.GetProperty("applied").GetBoolean());
        Assert.False(inbound.Json.GetProperty("isExport").GetBoolean());
        Assert.DoesNotContain("Private guide body.", inbound.Out);
        Assert.DoesNotContain("synthetic-secret", inbound.Out);
        Assert.NotEqual(0, (await f.Run("-p", "other", "skills", "show", "check-build")).Code);
        Assert.True((await f.Ok([.. import, "--apply"])).Json.GetProperty("applied").GetBoolean());
        Assert.Contains("Private guide body.", (await f.Ok("-p", "other", "skills", "show", "check-build")).Out);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RoutinesSupportJitterCatchUpChangesRearmingAndTransientManualContext()
    {
        using var f = new CliFixture();
        var once = await f.Ok("routines", "add", "--name", "Review", "--schedule", "in 30m", "--prompt", "Review logs.",
            "--repeat", "once", "--json");
        string id = once.Json.GetProperty("id").GetString()!;
        Assert.Equal(1, once.Json.GetProperty("repeat").GetInt32());
        await f.Ok("routines", "run", id, "--prompt", "Include elapsed time.");
        var prompt = Assert.Single(f.Requests).Messages.Last(m => m.Role == "user").Content;
        Assert.Contains("Review logs.", prompt);
        Assert.Contains("Include elapsed time.", prompt);
        Assert.DoesNotContain("Include elapsed time.", (await f.Ok("routines", "show", id)).Out);
        var due = await f.Ok("routines", "resume", id, "--run-now", "--json");
        Assert.False(due.Json.GetProperty("completed").GetBoolean());
        Assert.Equal(0, due.Json.GetProperty("runCount").GetInt32());
        Assert.Single(f.Requests);
        var rearmed = await f.Ok("routines", "resume", id, "--schedule", "in 20m", "--json");
        Assert.True(rearmed.Json.GetProperty("nextRunAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        var repeating = await f.Ok("routines", "update", id, "--schedule", "0 9 * * *", "--repeat", "forever",
            "--jitter-seconds", "42", "--skip-missed", "--json");
        Assert.False(repeating.Json.TryGetProperty("repeat", out _));
        Assert.False(repeating.Json.GetProperty("catchUp").GetBoolean());
        Assert.Equal(42, repeating.Json.GetProperty("jitterSeconds").GetInt32());
        var changed = await f.Ok("routines", "update", id, "--repeat", "2", "--catch-up", "--json");
        Assert.Equal(2, changed.Json.GetProperty("repeat").GetInt32());
        Assert.True(changed.Json.GetProperty("catchUp").GetBoolean());
        Assert.Equal(2, (await f.Run("routines", "update", id, "--skip-missed", "--catch-up")).Code);
        Assert.Equal(2, (await f.Run("routines", "update", id, "--jitter-seconds", "3601")).Code);
    }

    [Fact]
    public async Task DockerAndToolsetPreferencesRoundTripWithoutLaunchingExecutables()
    {
        using var f = new CliFixture();
        string executable = Path.Combine(f.Workspace, "docker.exe");
        Assert.Equal(2, (await f.Run("config", "set", "docker-network", "true")).Code);
        await f.Ok("config", "set", "docker-image", "example/tools:dev");
        Assert.False((await f.Ok("config", "get", "docker-network", "--json")).Json.GetBoolean());
        Assert.False((await f.Ok("config", "get", "docker-writable", "--json")).Json.GetBoolean());
        await f.Ok("config", "set", "docker-executable", executable);
        await f.Ok("config", "set", "docker-writable", "yes");
        await f.Ok("config", "set", "docker-network", "yes");
        await f.Ok("config", "set", "disabled-toolsets", "Files,Terminal");
        var settings = f.Profile.Load();
        Assert.Equal(executable, (await f.Ok("config", "get", "docker-executable", "--json")).Json.GetString());
        Assert.Equal("example/tools:dev", (await f.Ok("config", "get", "docker-image", "--json")).Json.GetString());
        Assert.True(settings.Docker!.AllowNetwork);
        Assert.True(settings.Docker.WritableWorkspace);
        Assert.False(settings.Allows("read_file"));
        Assert.False(settings.Allows("terminal"));
        await f.Ok("config", "unset", "docker-image");
        await f.Ok("config", "unset", "disabled-toolsets");
        Assert.Null(f.Profile.Load().Docker);
        Assert.Equal(Toolset.None, f.Profile.Load().DisabledToolsets);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MessagingStatusChecksEmailAndTelegramWithoutConnecting(bool email)
    {
        using var f = new CliFixture();
        const string fakeToken = "123456789:placeholder_FOR_LOCAL_TESTS";
        var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(CliApplication).Assembly.Location, "--home", f.Root, "messaging", "status", "--json" },
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string key in command.Environment.Keys.ToArray())
            if (new[] { "TELEGRAM_", "DISCORD_", "SLACK_", "MATRIX_", "SIGNAL_", "WHATSAPP_", "MATTERMOST_", "EMAIL_" }
                .Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                command.Environment.Remove(key);
        async Task<CliResult> ProbeAsync()
        {
            using var child = Process.Start(command)!;
            var stdout = child.StandardOutput.ReadToEndAsync(f.Token);
            var stderr = child.StandardError.ReadToEndAsync(f.Token);
            try { await child.WaitForExitAsync(f.Token).WaitAsync(TimeSpan.FromSeconds(30), f.Token); }
            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            return new CliResult(child.ExitCode, await stdout, await stderr);
        }

        if (email)
        {
            command.Environment["EMAIL_ENABLED"] = "true";
            command.Environment["EMAIL_ADDRESS"] = "hermes@bot.test";
            command.Environment["EMAIL_PASSWORD"] = "synthetic-password";
            command.Environment["EMAIL_IMAP_HOST"] = "imap.bot.test";
            command.Environment["EMAIL_SMTP_HOST"] = "smtp.bot.test";
            command.Environment["EMAIL_ALLOWED_USERS"] = "owner@example.test";
            var incomplete = await ProbeAsync();
            Assert.NotEqual(0, incomplete.Code);
            Assert.DoesNotContain("synthetic-password", incomplete.Out + incomplete.Error);
            command.Environment["EMAIL_AUTHSERV_ID"] = "mx.trusted.test";
            var ready = await ProbeAsync();
            Assert.True(ready.Code == 0, ready.Error);
            Assert.Equal("email", Assert.Single(ready.Json.EnumerateArray()).GetString());
            Assert.DoesNotContain("synthetic-password", ready.Out + ready.Error);
            return;
        }

        command.Environment["TELEGRAM_BOT_TOKEN"] = fakeToken;
        command.Environment["TELEGRAM_ALLOWED_USERS"] = "42";
        command.Environment["TELEGRAM_TRANSCRIBE_VOICE"] = "true";
        var missing = await ProbeAsync();
        Assert.Equal(1, missing.Code);
        Assert.Contains("transcription", missing.Error);
        Assert.DoesNotContain(fakeToken, missing.Out + missing.Error);
        f.Profile.Save(f.Profile.Load() with { Transcription = new("http://127.0.0.1:8000/v1", "fixture") });
        var enabled = await ProbeAsync();
        Assert.True(enabled.Code == 0, enabled.Error);
        Assert.Equal("telegram", Assert.Single(enabled.Json.EnumerateArray()).GetString());
        Assert.DoesNotContain(fakeToken, enabled.Out + enabled.Error);
    }
}
