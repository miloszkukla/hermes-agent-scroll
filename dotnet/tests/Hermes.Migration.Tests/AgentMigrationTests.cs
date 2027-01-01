using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Migration.Tests;

public sealed class AgentMigrationTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-agent-import-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Join(_home.FullName, "source");
    private string Root => Path.Join(_home.FullName, "native");
    private string Destination => Path.Join(Root, "profiles", "bridge");
    private const string Guide = """
        ---
        name: review
        description: Review a short text
        ---

        Check all names.
        """;
    private const string Instructions = "Use metric units.\r\n§\r\nLabel measurements.";
    private const string Rule = """
        ---
        description: Metadata should be excluded.
        globs:
          - "*.md"
        alwaysApply: false
        ---
        Use active voice.
        """;

    public AgentMigrationTests() => Directory.CreateDirectory(Source);
    public void Dispose() => _home.Delete(true);

    private string PathFor(string relative)
    {
        string path = Path.Join(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private void Write(string relative, string body) => File.WriteAllText(PathFor(relative), body);

    private MigrationPreview Preview(MigrationKind kind, MigrationOptions? options = null) =>
        AgentMigration.Preview(kind, Source, Root, "bridge", options, Token);

    private string[] Snapshot() => Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(p => p + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    [Theory]
    [InlineData(MigrationKind.ClaudeCode, "CLAUDE.md", "claude-code-imports")]
    [InlineData(MigrationKind.Codex, "AGENTS.md", "codex-imports")]
    [InlineData(MigrationKind.Cursor, "AGENTS.md", "cursor-imports")]
    public void Selected_text_creates_a_fresh_local_profile_without_inspecting_credentials(
        MigrationKind kind, string instruction, string category)
    {
        Write(instruction, Instructions);
        Write("skills/review/SKILL.md", Guide + "\napi_key=synthetic-private-value");
        Write("skills/review/scripts/task.sh", "synthetic-private-value");
        Write("skills/review/assets/other.md", "synthetic-private-value");
        Write("skills/review/nested/deeper/SKILL.md", Guide.Replace("review", "deeper"));
        foreach (string excluded in new[] { ".env", ".credentials.json", "auth.json", "cli-config.json", "settings.json",
            "mcp.json", "config.toml", "settings.local.json", "commands/demo.md", "projects/project/memory/MEMORY.md",
            "state.db", "SOUL.md", "sessions/2026/example.jsonl", "memories/rollout_summaries/prior.md",
            "skills/.system/hidden/SKILL.md", instruction == "CLAUDE.md" ? "AGENTS.md" : "CLAUDE.md" })
            File.WriteAllBytes(PathFor(excluded), [0, 0xff, 0xab]);

        var hashes = Snapshot();
        var preview = Preview(kind);
        Assert.Equal(kind, preview.Kind);
        Assert.False(preview.IsOpenClaw);
        Assert.False(preview.Options.Provider);
        Assert.False(preview.Options.Sessions);
        Assert.Equal(kind != MigrationKind.ClaudeCode, preview.Options.Memory);
        Assert.Null(preview.Provider);
        Assert.Null(preview.Model);
        Assert.False(preview.Identity);
        Assert.True(preview.Instructions);
        Assert.Equal(1, preview.MemoryFiles);
        Assert.Equal(2, preview.MemoryEntries);
        Assert.Equal(1, preview.Skills);
        Assert.Equal(0, preview.Sessions);
        Assert.Contains(preview.Warnings, warning => warning.Contains("Global instructions"));
        if (kind == MigrationKind.ClaudeCode)
            Assert.Contains(preview.Warnings, warning => warning.Contains("slash commands"));
        string report = JsonSerializer.Serialize(preview);
        Assert.DoesNotContain("private-value", report);
        Assert.DoesNotContain("metric units", report);
        Assert.DoesNotContain("Check all names", report);
        Assert.False(Directory.Exists(Root));
        Assert.Equal(hashes, Snapshot());

        var profile = HermesMigration.Import(preview, Token);
        Assert.False(File.Exists(profile.IdentityPath));
        Assert.False(File.Exists(profile.SessionsPath));
        Assert.Equal(Destination, profile.Home);
        var settings = profile.Load();
        Assert.Equal(AccessMode.Ask, settings.Access);
        Assert.Empty(settings.Model);
        Assert.Empty(settings.KeyVariable);
        Assert.Empty(settings.Instructions);
        Assert.Null(settings.Workspace);
        Assert.Equal(["Use metric units.", "Label measurements."], new MemoryStore(profile.Home).Read("memory"));
        Assert.Equal(Guide + "\napi_key=***", new SkillCatalog(profile.Home).Read(category + "/review"));
        foreach (string path in Directory.EnumerateFiles(Destination, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("private-value", File.ReadAllText(path));
        Assert.False(Directory.Exists(Path.Join(Destination, "skills", category, "review", "scripts")));
        Assert.Equal([Destination], Directory.EnumerateDirectories(Path.Join(Root, "profiles")));
        Assert.Equal(hashes, Snapshot());
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(preview, Token));
    }

    [Fact]
    public void Codex_notes_are_deduplicated_in_filename_order_and_hidden_and_nested_files_are_ignored()
    {
        Write("AGENTS.md", Instructions);
        Write("memories/02.md", "Publish a checklist.\n§\nUse metric units.");
        Write("memories/01.md", "Label measurements.\n§\nUse examples.");
        Write("memories/empty.md", "\n  ");
        foreach (string excluded in new[] { "memories/.private.md", "memories/other.json", "memories/subfolder/nested.md",
            "rules/cursor.md", "CLAUDE.md", "skills/category/review/SKILL.md" })
            Write(excluded, "Excluded");
        var preview = Preview(MigrationKind.Codex);
        Assert.Equal(4, preview.MemoryEntries);
        Assert.Equal(0, preview.Skills);
        var profile = HermesMigration.Import(preview, Token);
        Assert.Equal(["Use metric units.", "Label measurements.", "Use examples.", "Publish a checklist."],
            new MemoryStore(profile.Home).Read("memory"));
        Assert.Empty(new MemoryStore(profile.Home).Read("user"));
    }

    [Fact]
    public void Cursor_discards_mdc_routing_metadata_and_explains_the_scope_change()
    {
        Write("AGENTS.md", "Start here.");
        Write("rules/c.mdc", Rule.ReplaceLineEndings("\r\n"));
        Write("rules/b.md", "Review samples.");
        Write("rules/a.mdc", "No metadata.");
        Write("rules/d.mdc", "  ---  \ndescription: hidden\n  ---\n...\n\rBody only.");
        Write("rules/e.mdc", "---\ndescription: unfinished\nNo closing marker.");
        Write("rules/f.mdc", "---\nkey: private-value\n---");
        Write("rules/g.mdc", "Use active voice.");
        Write("rules/nested/other.md", "Not global.");
        Write("memories/notes.md", "Not Cursor.");
        var preview = Preview(MigrationKind.Cursor);
        Assert.Equal(5, preview.MemoryEntries);
        Assert.Contains(preview.Warnings, item => item.Contains("profile-wide"));
        Assert.Contains(preview.Warnings, item => item.Contains("Skipped 1 Cursor"));
        var profile = HermesMigration.Import(preview, Token);
        Assert.Equal(["Start here.", "No metadata.", "Review samples.", "Use active voice.", "Body only."],
            new MemoryStore(profile.Home).Read("memory"));
    }

    [Fact]
    public void Cursor_category_paths_are_flattened_and_the_first_compatible_guide_wins()
    {
        Write("skills/Editorial Team/sub/deeper/review/SKILL.md", Guide);
        Write("skills/other/review/SKILL.md", Guide + "\nDuplicate");
        Write("skills/other/Bad Name/SKILL.md", Guide.Replace("review", "Bad Name"));
        Write("skills/other/mismatch/SKILL.md", Guide);
        Write("skills/other/invalid/SKILL.md", "Missing metadata");
        Write("skills/other/second/SKILL.md", Guide.Replace("review", "second"));
        var preview = Preview(MigrationKind.Cursor);
        Assert.Equal(2, preview.Skills);
        Assert.Contains(preview.Warnings, item => item.Contains("Skipped 4 duplicate"));
        var profile = HermesMigration.Import(preview, Token);
        var skills = new SkillCatalog(profile.Home);
        Assert.Equal(Guide, skills.Read("cursor-imports/review"));
        Assert.Equal(Guide.Replace("review", "second"), skills.Read("cursor-imports/second"));
        Assert.False(Directory.Exists(Path.Join(profile.Home, "skills", "Editorial Team")));
    }

    [Theory]
    [InlineData(MigrationKind.ClaudeCode, "CLAUDE.md", "memories/first.md", false)]
    [InlineData(MigrationKind.Codex, "AGENTS.md", "memories/first.md", true)]
    [InlineData(MigrationKind.Cursor, "AGENTS.md", "rules/first.md", true)]
    public void Global_instructions_notes_and_skills_have_independent_selection(
        MigrationKind kind, string instruction, string note, bool supportsNotes)
    {
        Write(instruction, Instructions);
        Write(note, "A note.");
        Write("skills/review/SKILL.md", Guide);
        var instructions = Preview(kind, new(Memory: false, Skills: false));
        Assert.True(instructions.Instructions);
        Assert.Equal(2, instructions.MemoryEntries);
        Assert.Equal(0, instructions.Skills);

        var notes = Preview(kind, new(Identity: false, Skills: false));
        Assert.False(notes.Instructions);
        Assert.Equal(supportsNotes ? 1 : 0, notes.MemoryEntries);
        Assert.Equal(0, notes.Skills);
        var neither = Preview(kind, new(Identity: false, Memory: false, Skills: false));
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(neither, Token));
        Assert.False(Directory.Exists(Root));

        var skills = Preview(kind, new(Identity: false, Memory: false));
        Assert.Equal(0, skills.MemoryEntries);
        var profile = HermesMigration.Import(skills, Token);
        Assert.Empty(new MemoryStore(profile.Home).Read("memory"));
    }

    [Theory]
    [InlineData(MigrationKind.ClaudeCode, "CLAUDE.md")]
    [InlineData(MigrationKind.Codex, "memories/notes.md")]
    [InlineData(MigrationKind.Cursor, "rules/first.mdc")]
    public void Selected_text_masks_private_key_blocks_tokens_and_assignments(MigrationKind kind, string file)
    {
        Write(file, """
            Example header. Authorization: Bearer synthetic-private-value
            OPENAI_API_KEY=synthetic-private-value
            -----BEGIN PRIVATE KEY-----
            synthetic-private-value
            -----END PRIVATE KEY-----
            https://user:synthetic-private-value@localhost/
            sk-synthetic-private-value
            """);
        var preview = Preview(kind);
        var profile = HermesMigration.Import(preview, Token);
        var entry = Assert.Single(new MemoryStore(profile.Home).Read("memory"));
        Assert.Contains("Example header.", entry);
        Assert.DoesNotContain("synthetic-private-value", entry);
        Assert.DoesNotContain("synthetic-private-value", JsonSerializer.Serialize(preview));
    }

    [Theory]
    [InlineData(MigrationKind.ClaudeCode, "CLAUDE.md")]
    [InlineData(MigrationKind.Codex, "memories/notes.md")]
    [InlineData(MigrationKind.Cursor, "rules/first.mdc")]
    [InlineData(MigrationKind.Cursor, "skills/category/deeper/review/SKILL.md")]
    public void Changed_source_invalidates_the_preview_even_if_only_discarded_metadata_changes(MigrationKind kind, string file)
    {
        Write(file, file.EndsWith("SKILL.md", StringComparison.Ordinal) ? Guide : Rule);
        var preview = Preview(kind);
        Assert.False(Directory.Exists(Root));
        Write(file, file.EndsWith("SKILL.md", StringComparison.Ordinal)
            ? Guide + "\nCheck citations." : Rule.Replace("false", "true"));
        var error = Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(preview, Token));
        Assert.Contains("changed", error.Message);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void An_excluded_file_can_change_but_a_new_selected_note_requires_a_fresh_preview()
    {
        Write("AGENTS.md", Instructions);
        var preview = Preview(MigrationKind.Codex);
        Write("memories/later.md", "Additional note.");
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(preview, Token));
        var filtered = Preview(MigrationKind.Codex, new(Memory: false));
        Write("memories/later.md", "Changed note.");
        Write("config.toml", "invalid toml");
        var profile = HermesMigration.Import(filtered, Token);
        Assert.Equal(["Use metric units.", "Label measurements."], new MemoryStore(profile.Home).Read("memory"));
    }

    [Theory]
    [InlineData(MigrationKind.ClaudeCode, "CLAUDE.md")]
    [InlineData(MigrationKind.Codex, "memories/notes.md")]
    [InlineData(MigrationKind.Cursor, "rules/first.mdc")]
    [InlineData(MigrationKind.Cursor, "skills/category/deeper/review/SKILL.md")]
    public void Foreign_links_are_rejected_on_recheck(MigrationKind kind, string target)
    {
        if (OperatingSystem.IsWindows())
            return;
        Write(target, Guide);
        var preview = Preview(kind);
        string original = PathFor(target);
        string moved = Path.Join(_home.FullName, "outside.md");
        File.Move(original, moved);
        File.CreateSymbolicLink(original, moved);
        Assert.Throws<UnauthorizedAccessException>(() => HermesMigration.Import(preview, Token));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Cursor_folder_links_are_rejected_without_traversal_and_excluded_sections_are_untouched()
    {
        if (OperatingSystem.IsWindows())
            return;
        Write("AGENTS.md", Instructions);
        Directory.CreateSymbolicLink(PathFor("skills/category/deeper"), Source);
        Assert.Throws<UnauthorizedAccessException>(() => Preview(MigrationKind.Cursor));
        var preview = Preview(MigrationKind.Cursor, new(Skills: false));
        Assert.Equal(0, preview.Skills);
        Assert.Equal(2, preview.MemoryEntries);
    }

    [Theory]
    [InlineData(MigrationKind.ClaudeCode, "CLAUDE.md")]
    [InlineData(MigrationKind.Codex, "memories/notes.md")]
    [InlineData(MigrationKind.Cursor, "rules/first.mdc")]
    public void Invalid_selected_text_is_never_transcoded_silently(MigrationKind kind, string file)
    {
        File.WriteAllBytes(PathFor(file), [0, 0xff, 0xab]);
        Assert.Throws<InvalidDataException>(() => Preview(kind));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void A_large_collection_can_be_excluded_without_losing_the_instructions()
    {
        Write("AGENTS.md", "Concise.");
        Write("memories/a.md", new string('a', 150000));
        Write("memories/b.md", new string('日', 45000));
        Assert.Throws<InvalidDataException>(() => Preview(MigrationKind.Codex));
        var preview = Preview(MigrationKind.Codex, new(Memory: false));
        Assert.Equal(1, preview.MemoryEntries);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Cursor_traversal_has_a_depth_limit()
    {
        Write("skills/" + string.Join('/', Enumerable.Repeat("next", 16)) + "/review/SKILL.md", Guide);
        Assert.Throws<InvalidDataException>(() => Preview(MigrationKind.Cursor));
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData(MigrationKind.ClaudeCode)]
    [InlineData(MigrationKind.Codex)]
    [InlineData(MigrationKind.Cursor)]
    public void Cancellation_and_nested_destinations_do_not_publish(MigrationKind kind)
    {
        Write("skills/review/SKILL.md", Guide);
        var preview = Preview(kind);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => AgentMigration.Preview(kind, Source, Root, "bridge",
            cancellationToken: stop.Token));
        Assert.Throws<OperationCanceledException>(() => HermesMigration.Import(preview, stop.Token));
        Assert.Throws<InvalidOperationException>(() => AgentMigration.Preview(kind, Source, Source, "bridge",
            cancellationToken: Token));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Unknown_kind_is_rejected_before_source_selection()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Preview((MigrationKind)99));
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData(MigrationKind.Hermes, "SOUL.md", "memories/MEMORY.md")]
    [InlineData(MigrationKind.OpenClaw, "workspace/SOUL.md", "workspace/MEMORY.md")]
    public void Generic_entry_point_preserves_existing_profiles(MigrationKind kind, string identity, string memory)
    {
        Write(identity, "Identity.");
        Write(memory, Instructions);
        var preview = Preview(kind);
        Assert.True(preview.Identity);
        Assert.False(preview.Instructions);
        Assert.Equal(2, preview.MemoryEntries);
        Assert.Equal(kind == MigrationKind.OpenClaw, preview.IsOpenClaw);
        var profile = HermesMigration.Import(preview, Token);
        Assert.Equal("Identity.", File.ReadAllText(profile.IdentityPath));
        Assert.Equal(["Use metric units.", "Label measurements."], new MemoryStore(profile.Home).Read("memory"));
    }
}
