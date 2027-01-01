using Hermes.Application;
using Hermes.Runtime;

namespace Hermes.Cli.Tests;

public sealed class CommandTests
{
    [Theory]
    [InlineData("--unknown")]
    [InlineData("--api-key=never-display")]
    [InlineData("--max-turns=0")]
    [InlineData("--profile=../unsafe")]
    [InlineData("--format=yaml")]
    [InlineData("--run-budget=-1")]
    [InlineData("--key-env=not-an-environment-variable")]
    [InlineData("--base-url=http://example.org/v1")]
    [InlineData("--access=unlimited")]
    [InlineData("--provider=unknown")]
    public async Task InvalidOptionsNeverReachTheModel(string option)
    {
        using var f = new CliFixture();
        var result = await f.Run("-z", "prompt", option);
        Assert.Equal(2, result.Code);
        Assert.DoesNotContain("never-display", result.Error);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task UnknownOrConflictingCommandDoesNotStartChat()
    {
        using var f = new CliFixture();
        var bad = await f.Run("misspelled");
        Assert.Equal(2, bad.Code);
        Assert.Equal(2, (await f.Run("-z", "example", "--interactive")).Code);
        Assert.Equal(2, (await f.Run("-z", "example", "--query-file", "other")).Code);
        Assert.Equal(2, (await f.Run("-z", "example", "--resume", "name", "--continue")).Code);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task TemporaryEndpointCannotInheritSavedCredential()
    {
        using var f = new CliFixture();
        f.Profile.Save(f.Profile.Load() with { KeyVariable = "HERMES_CLI_TEST_UNSET_TOKEN" });
        var result = await f.Ok("-z", "test", "--base-url", "http://127.0.0.1:8123/v1", "--protocol", "responses");
        Assert.Equal("Hello λ", result.Out.TrimEnd());
        var request = Assert.Single(f.Requests);
        Assert.Null(request.Options.ApiKey);
        Assert.Equal(ProviderKind.Responses, request.Options.Kind);
        Assert.Equal("HERMES_CLI_TEST_UNSET_TOKEN", f.Profile.Load().KeyVariable);
        Assert.Equal("http://localhost:11434/v1", f.Profile.Load().BaseUrl);
    }

    [Fact]
    public async Task SetupAndConfigPersistOnlyToNamedProfile()
    {
        using var f = new CliFixture();
        await f.Ok("profiles", "create", "lab");
        await f.Ok("--profile", "lab", "setup", "--provider", "lm-studio", "--model", "lab-model", "--read-only");
        await f.Ok("-p", "lab", "config", "set", "output-tokens", "2000");
        var profile = new Profile(f.Root, "lab");
        var settings = profile.Load();
        Assert.Equal(2000, settings.OutputTokens);
        Assert.Equal(AccessMode.ReadOnly, settings.Access);
        Assert.Equal("lab-model", settings.Model);
        Assert.Equal("http://localhost:1234/v1", settings.BaseUrl);
        Assert.Equal("stored-model", f.Profile.Load().Model);
        Assert.Equal("lab-model", (await f.Ok("-p", "lab", "config", "get", "model")).Out.Trim());
        f.Profile.Save(f.Profile.Load() with
        {
            Transcription = new("http://127.0.0.1:8000/v1", "fixture", Prompt: "private-hint"),
            Speech = new("http://127.0.0.1:8000/v1", "fixture", Instructions: "private-voice")
        });
        Assert.DoesNotContain("private", (await f.Ok("config", "show", "--json")).Out);
        await f.Ok("config", "set", "subagent-limit", "2");
        Assert.Equal(2, f.Profile.Load().SubagentLimit);
        Assert.Equal(2, (await f.Ok("profiles", "--json")).Json.GetArrayLength());
        Assert.Equal(2, (await f.Run("profiles", "create", "lab")).Code);
        Assert.Equal("LM Studio", (await f.Ok("-p", "lab", "config", "get", "provider")).Out.Trim());
        Assert.Equal("null", (await f.Ok("-p", "lab", "config", "get", "workspace", "--json")).Out.Trim());
        Assert.Equal("25", (await f.Ok("-p", "lab", "config", "get", "max-turns")).Out.Trim());
    }

    [Fact]
    public async Task BranchArchiveExportAndImportPreserveConversationBoundaries()
    {
        using var f = new CliFixture();
        string id = (await f.Ok("-z", "a distinctive mango", "--json")).Json.GetProperty("session_id").GetString()!;
        string branch = (await f.Ok("sessions", "branch", id, "--json")).Json.GetProperty("id").GetString()!;
        Assert.NotEqual(id, branch);
        await f.Ok("sessions", "rename", branch, "Second", "copy");
        await f.Ok("sessions", "archive", branch);
        var archived = (await f.Ok("sessions", "list", "--archived", "--json")).Json;
        Assert.Equal("Second copy", archived[0].GetProperty("title").GetString());
        var hit = (await f.Ok("search", "mango", "--json")).Json;
        Assert.Equal(id, hit[0].GetProperty("session").GetProperty("id").GetString());
        string file = Path.Combine(f.Root, "conversation.json");
        await f.Ok("sessions", "export", id, "--output", file);
        Assert.Equal(2, (await f.Run("sessions", "export", id, "--output", file)).Code);
        var migrated = (await f.Ok("sessions", "import", file, "--json")).Json[0];
        Assert.NotEqual(id, migrated.GetProperty("id").GetString());
        Assert.False(migrated.TryGetProperty("workspace", out _));
        var markdown = await f.Ok("export", id, "--format", "md");
        Assert.DoesNotContain("private", markdown.Out);
        Assert.Contains("mango", markdown.Out);
        Assert.Equal(2, (await f.Run("sessions", "delete", id)).Code);
        await f.Ok("sessions", "delete", id, "--yes");
        Assert.NotEqual(0, (await f.Run("history", id)).Code);
    }

    [Fact]
    public async Task SkillLibraryAndNotesAreEditableAndScoped()
    {
        using var f = new CliFixture();
        await f.Ok("skills", "create", "check-build", "--description", "How to check a build", "Build first and verify logs.");
        var guide = await f.Ok("skills", "show", "check-build");
        Assert.Contains("Build first", guide.Out);
        await f.Ok("-z", "go", "-s", "check-build");
        Assert.Contains("Build first", Assert.Single(f.Requests).Messages.Last().Content);
        Assert.Equal(2, (await f.Run("skills", "delete", "check-build")).Code);
        await f.Ok("skills", "delete", "check-build", "--yes");
        Assert.NotEqual(0, (await f.Run("skills", "show", "check-build")).Code);
        await f.Ok("memory", "add", "The current theme is mint.");
        await f.Ok("memory", "patch", "mint", "plum");
        var notes = (await f.Ok("memory", "--json")).Json;
        Assert.Equal("The current theme is plum.", notes[0].GetString());
        Assert.Equal(0, (await f.Ok("memory", "--target", "user", "--json")).Json.GetArrayLength());
        await f.Ok("memory", "remove", "plum");
        Assert.Equal(0, (await f.Ok("memory", "--json")).Json.GetArrayLength());
    }

    [Fact]
    public async Task RoutinesRunAndReportResultsAgainstTheCorrectProfile()
    {
        using var f = new CliFixture();
        var row = (await f.Ok("cron", "add", "--name", "Weekly", "--schedule", "@weekly", "--prompt", "summarize", "--json")).Json;
        string id = row.GetProperty("id").GetString()!;
        await f.Ok("cron", "pause", id);
        Assert.True((await f.Ok("cron", "list", "--json")).Json[0].GetProperty("paused").GetBoolean());
        await f.Ok("cron", "resume", id);
        var run = await f.Ok("cron", "run", id);
        Assert.Contains("Hello λ", run.Out);
        Assert.Equal("Succeeded", (await f.Ok("cron", "history", id, "--json")).Json[0].GetProperty("status").GetString());
        await f.Ok("cron", "delete", id, "--yes");
        Assert.Equal(0, (await f.Ok("cron", "--json")).Json.GetArrayLength());
    }

    [Fact]
    public async Task MigrationDoesNotCreateDestinationUntilExplicitApply()
    {
        using var f = new CliFixture();
        string source = Directory.CreateDirectory(Path.Combine(f.Root, "legacy")).FullName;
        string original = Path.Combine(source, "SOUL.md");
        await File.WriteAllTextAsync(original, "Test identity", f.Token);
        string destination = Path.Combine(f.Root, "profiles", "recovered");
        string[] command = ["migrate", source, "--name", "recovered", "--no-provider", "--json"];
        var report = (await f.Ok(command)).Json;
        Assert.True(report.GetProperty("identity").GetBoolean());
        Assert.False(report.GetProperty("applied").GetBoolean());
        Assert.False(Directory.Exists(destination));
        var imported = (await f.Ok([.. command, "--apply"])).Json;
        Assert.True(imported.GetProperty("applied").GetBoolean());
        Assert.Equal("Test identity", await File.ReadAllTextAsync(Path.Combine(destination, "SOUL.md"), f.Token));
        Assert.Equal("Test identity", await File.ReadAllTextAsync(original, f.Token));
        Assert.NotEqual(0, (await f.Run([.. command, "--apply"])).Code);
    }

    [Fact]
    public async Task BoardRunRequiresInteractiveConsentBeforePostingReview()
    {
        using var f = new CliFixture();
        var id = (await f.Ok("kanban", "create", "Draft release notes", "--json")).Json.GetProperty("id").GetString()!;
        Assert.NotEqual(0, (await f.Run("kanban", "run", id, "--yes")).Code);
        await f.RunWith("n\n", true, "kanban", "run", id);
        Assert.Empty(f.Requests);
        var accepted = await f.RunWith("yes\n", true, "kanban", "run", id);
        Assert.Equal(0, accepted.Code);
        Assert.Contains("Draft release notes", accepted.Error);
        Assert.Contains("Ready for review", accepted.Out);
        Assert.Empty(Assert.Single(f.Requests).Tools);
        var details = (await f.Ok("kanban", "show", id, "--json")).Json;
        Assert.Equal("review", details.GetProperty("task").GetProperty("status").GetString());
    }

    [Fact]
    public async Task KanbanDependenciesAndCommentsRoundTrip()
    {
        using var f = new CliFixture();
        string parent = (await f.Ok("kanban", "create", "Build", "--json")).Json.GetProperty("id").GetString()!;
        string child = (await f.Ok("kanban", "create", "Review", "--parent", parent, "--json")).Json.GetProperty("id").GetString()!;
        await f.Ok("kanban", "assign", child, "reviewer");
        await f.Ok("kanban", "comment", child, "Check the logs");
        var details = (await f.Ok("kanban", "show", child, "--json")).Json;
        Assert.Equal(parent, details.GetProperty("parents")[0].GetProperty("id").GetString());
        Assert.Equal("reviewer", details.GetProperty("task").GetProperty("assignee").GetString());
        Assert.Equal("Check the logs", details.GetProperty("comments")[0].GetProperty("body").GetString());
        Assert.Equal("todo", details.GetProperty("task").GetProperty("status").GetString());
        await f.Ok("kanban", "done", parent, "Built successfully");
        var released = (await f.Ok("kanban", "show", child, "--json")).Json;
        Assert.Equal("ready", released.GetProperty("task").GetProperty("status").GetString());
        await f.Ok("kanban", "unlink", parent, child);
        Assert.Equal(1, (await f.Ok("kanban", "list", "--assignee", "reviewer", "--json")).Json.GetArrayLength());
    }
}
