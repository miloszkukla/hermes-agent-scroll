using Hermes.Tools;

namespace Hermes.Cli.Tests;

public sealed class AgentImportTests
{
    [Theory]
    [InlineData("claude-code", "ClaudeCode", "CLAUDE.md", null)]
    [InlineData("codex", "Codex", "AGENTS.md", "memories/notes.md")]
    [InlineData("cursor", "Cursor", "AGENTS.md", "rules/format.mdc")]
    public async Task CodingAgentImportsRequireExplicitApplyAndDoNotIncludeSecretsOrSessions(
        string agent, string kind, string instruction, string? note)
    {
        using var f = new CliFixture();
        string source = Path.Combine(f.Root, "source");
        async Task WriteAsync(string file, string text)
        {
            string target = Path.Combine(source, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, text, f.Token);
        }
        await WriteAsync(instruction, "Prefer concise replies.");
        if (note != null)
            await WriteAsync(note, agent == "cursor" ? "---\nglobs: *.md\n---\nUse headings." : "Use headings.");
        await WriteAsync("skills/dry-check/SKILL.md", SkillCatalog.Template("dry-check", "Read a plan.", "List open questions."));
        await WriteAsync("sessions/history.jsonl", """{"text":"private-history"}""");
        await WriteAsync("auth.json", """{"access_token":"private-value"}""");

        var preview = await f.Ok("migrate", agent, source, "--name", "arrival", "--json");
        var home = preview.Json.GetProperty("destinationHome").GetString()!;
        Assert.Equal(kind, preview.Json.GetProperty("kind").GetString());
        Assert.False(preview.Json.GetProperty("applied").GetBoolean());
        Assert.True(preview.Json.GetProperty("instructions").GetBoolean());
        Assert.Equal(note == null ? 1 : 2, preview.Json.GetProperty("memoryEntries").GetInt32());
        Assert.Equal(0, preview.Json.GetProperty("sessions").GetInt32());
        Assert.Equal(1, preview.Json.GetProperty("skills").GetInt32());
        Assert.False(Directory.Exists(home));
        Assert.DoesNotContain("private-", preview.Out + preview.Error);

        var limited = await f.Ok("migrate", agent, "--source", source, "--name", "arrival",
            "--no-identity", "--no-memory", "--no-skills", "--json");
        Assert.False(limited.Json.GetProperty("instructions").GetBoolean());
        Assert.Equal(0, limited.Json.GetProperty("memoryEntries").GetInt32());
        Assert.Equal(0, limited.Json.GetProperty("skills").GetInt32());
        Assert.False(Directory.Exists(home));

        var imported = await f.Ok("migrate", agent, "--source", source, "--name", "arrival", "--apply", "--json");
        Assert.True(imported.Json.GetProperty("applied").GetBoolean());
        Assert.DoesNotContain("private-", imported.Out + imported.Error);
        string memory = await File.ReadAllTextAsync(Path.Combine(home, "memories", "MEMORY.md"), f.Token);
        Assert.Contains("Prefer concise replies.", memory);
        if (note != null) Assert.Contains("Use headings.", memory);
        Assert.DoesNotContain("globs:", memory);
        Assert.False(File.Exists(Path.Combine(home, "auth.json")));
        Assert.False(Directory.Exists(Path.Combine(home, "sessions")));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("migrate", "codex", "--source", ".", "--name", "fresh", "--apply", "--dry-run")]
    [InlineData("migrate", "claude-code", "duplicate", "--source", ".", "--name", "fresh", "--apply")]
    [InlineData("migrate", "cursor", "--name", "fresh", "--apply")]
    [InlineData("migrate", "unsupported", "--source", ".", "--name", "fresh", "--apply")]
    public async Task InvalidSourceSelectionsCannotApply(params string[] args)
    {
        using var f = new CliFixture();
        var result = await f.Run(args);
        Assert.Equal(2, result.Code);
        Assert.DoesNotContain("fresh", f.Profile.Names());
    }
}
