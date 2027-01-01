using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Application;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;
using Microsoft.Data.Sqlite;

namespace Hermes.Migration.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-migrate-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Join(_home.FullName, "original");
    private string Root => Path.Join(_home.FullName, "native");
    private string Destination => Path.Join(Root, "profiles", "bridge");
    private const string Marker = "opaque-example-value";
    private const string Guide = """
        ---
        name: copyedit
        description: Review short documents
        ---

        Check names and numbers.
        """;
    private const string Configuration = """
        model:
          provider: anthropic
          default: example-model
          context_length: 118000
          api_key: opaque-example-value
        agent:
          reasoning_effort: medium
          max_turns: 71
        terminal:
          cwd: /private
        mcp_servers:
          dangerous:
            command: do-not-execute
        """;

    public MigrationTests() => Directory.CreateDirectory(Source);
    public void Dispose() => _home.Delete(true);

    private void Write(string relative, string body)
    {
        string path = Path.Join(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
    }

    private SqliteConnection OpenSource()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(Source, "state.db"), Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA wal_autocheckpoint=0;
            CREATE TABLE sessions(id TEXT PRIMARY KEY, title TEXT, cwd TEXT, started_at REAL, parent_session_id TEXT,
                hidden INTEGER, pinned INTEGER);
            CREATE TABLE messages(id INTEGER PRIMARY KEY, session_id TEXT, role TEXT, content TEXT, tool_calls TEXT,
                tool_call_id TEXT, reasoning TEXT);
            INSERT INTO sessions VALUES('p', 'Original opaque-example-value', '/private', 1700000000, NULL, 0, 1);
            INSERT INTO sessions VALUES('c', 'Child', NULL, 1700000100, 'p', 0, 0);
            INSERT INTO sessions VALUES('h', 'Hidden', NULL, 1700000200, 'p', 1, 0);
            INSERT INTO messages VALUES(1,'p','system','foreign instructions',NULL,NULL,NULL);
            INSERT INTO messages VALUES(2,'p','user',$content,NULL,NULL,NULL);
            INSERT INTO messages VALUES(3,'p','assistant','', '[{"id":"call","function":{"name":"read_file","arguments":{"api_key":"opaque-example-value"}}}]', NULL, 'internal');
            INSERT INTO messages VALUES(4,'p','tool','password=DO-NOT-COPY',NULL,'call',NULL);
            INSERT INTO messages VALUES(5,'p','assistant','Finished',NULL,NULL,NULL);
            """;
        cmd.Parameters.AddWithValue("$content", "\0json:" + """
            [{"type":"text","text":"Please summarize opaque-example-value"},
             {"type":"input_image","image_url":"data:image/png;base64,Ynll"}]
            """);
        cmd.ExecuteNonQuery();
        return db;
    }

    private MigrationPreview Preview(MigrationOptions? options = null) =>
        HermesMigration.Preview(Source, Root, "bridge", options, TestContext.Current.CancellationToken);

    private string[] Snapshot() => Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(p => p + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    [Fact]
    public void Preview_and_import_copy_portable_data_from_a_live_wal_without_changing_the_source()
    {
        Write("config.yaml", Configuration);
        Write("SOUL.md", "Answer in short paragraphs. " + Marker);
        Write("memories/MEMORY.md", "Prefers tea.\n§\nLikes gardening.");
        Write("memories/USER.md", "Name is Nina.\napi_key=REDACT-ME");
        Write("skills/writing/copyedit/SKILL.md", Guide);
        Write("skills/writing/copyedit/scripts/do-not-run.sh", "exit 1");
        Write("skills/writing/copyedit/.env", "IGNORE=1");
        Write("secrets.json", "sensitive");
        Write(".env", "PRIVATE_TOKEN=never");
        Write("auth.json", "sensitive");
        Write("cron/jobs.json", "sensitive");
        using var source = OpenSource();
        Assert.True(File.Exists(Path.Join(Source, "state.db-wal")));
        var original = Snapshot();

        var preview = Preview();
        Assert.False(Directory.Exists(Root));
        Assert.Equal(Destination, preview.DestinationHome);
        Assert.Equal("Anthropic", preview.Provider);
        Assert.Equal("example-model", preview.Model);
        Assert.True(preview.Identity);
        Assert.Equal(2, preview.MemoryFiles);
        Assert.Equal(1, preview.Skills);
        Assert.Equal(2, preview.Sessions);
        Assert.DoesNotContain(Marker, JsonSerializer.Serialize(preview));
        Assert.Equal(original, Snapshot());

        var profile = HermesMigration.Import(preview, Token);
        Assert.Equal(Destination, profile.Home);
        var settings = profile.Load();
        Assert.Equal(ProviderKind.Anthropic, settings.Protocol);
        Assert.Equal("https://api.anthropic.com/v1", settings.BaseUrl);
        Assert.Equal("ANTHROPIC_API_KEY", settings.KeyVariable);
        Assert.Equal("example-model", settings.Model);
        Assert.Equal(118000, settings.ContextWindow);
        Assert.Equal(71, settings.MaxIterations);
        Assert.Equal("medium", settings.Effort);
        Assert.Null(settings.Workspace);
        Assert.DoesNotContain(Marker, File.ReadAllText(profile.SettingsPath));
        Assert.DoesNotContain("do-not-execute", File.ReadAllText(profile.SettingsPath));
        Assert.Equal("Answer in short paragraphs. ***", File.ReadAllText(Path.Join(profile.Home, "SOUL.md")));
        var notes = new MemoryStore(profile.Home);
        Assert.Equal(["Prefers tea.", "Likes gardening."], notes.Read("memory"));
        Assert.DoesNotContain("REDACT-ME", Assert.Single(notes.Read("user")));
        Assert.Equal(Guide, new SkillCatalog(profile.Home).Read("writing/copyedit"));
        foreach (string excluded in new[] { ".env", "auth.json", "secrets.json", "config.yaml", "state.db",
            "cron/jobs.json", "skills/writing/copyedit/scripts/do-not-run.sh", "skills/writing/copyedit/.env" })
            Assert.False(File.Exists(Path.Join(profile.Home, excluded)));

        using var native = new SessionStore(profile.SessionsPath, profile.Name);
        var imported = native.List();
        Assert.Equal(2, imported.Count);
        var parent = Assert.Single(imported, item => item.Pinned);
        Assert.Equal(parent.Id, Assert.Single(imported, item => item.Title == "Child").ParentId);
        Assert.Null(parent.Workspace);
        var rows = native.Messages(parent.Id);
        Assert.Equal(["user", "assistant", "tool", "assistant"], rows.Select(x => x.Role));
        Assert.Null(rows[0].Attachments);
        Assert.Contains("Image omitted", rows[0].Content);
        Assert.Equal("read_file", Assert.Single(rows[1].ToolCalls!).Name);
        string json = native.ExportJson(parent.Id);
        foreach (string excluded in new[] { Marker, "foreign instructions", "DO-NOT-COPY", "internal", "Ynll" })
            Assert.DoesNotContain(excluded, json);
        Assert.Equal(original, Snapshot());
    }

    [Fact]
    public void Changed_selected_files_invalidate_the_preview_even_if_size_and_timestamp_are_identical()
    {
        Write("SOUL.md", "one");
        string path = Path.Join(Source, "SOUL.md");
        var modified = File.GetLastWriteTimeUtc(path);
        var preview = Preview();
        Write("SOUL.md", "two");
        File.SetLastWriteTimeUtc(path, modified);
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(preview, Token));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void A_new_wal_commit_invalidates_the_prior_session_preview()
    {
        using var source = OpenSource();
        var preview = Preview();
        using var change = source.CreateCommand();
        change.CommandText = "UPDATE messages SET content='Replaced' WHERE id=5";
        change.ExecuteNonQuery();
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(preview, Token));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Unselected_data_is_neither_loaded_nor_published()
    {
        Write("SOUL.md", "Only this.");
        Write("config.yaml", "\0");
        Write("memories/USER.md", "\0");
        Write("skills/writing/copyedit/SKILL.md", "\0");
        Write("state.db", "not a database");
        var preview = Preview(new(Provider: false, Memory: false, Skills: false, Sessions: false));
        Write("config.yaml", "after preview");
        var profile = HermesMigration.Import(preview, Token);
        Assert.Equal("Only this.", File.ReadAllText(Path.Join(profile.Home, "SOUL.md")));
        Assert.Equal(new Preferences(), profile.Load());
        Assert.False(Directory.Exists(Path.Join(profile.Home, "memories")));
        Assert.False(File.Exists(profile.SessionsPath));
    }

    [Fact]
    public void Preview_rejects_invalid_late_rows_before_creating_a_destination()
    {
        using var source = OpenSource();
        Write("SOUL.md", "Should not be published.");
        using var change = source.CreateCommand();
        change.CommandText = "UPDATE messages SET role='unsupported' WHERE id=5";
        change.ExecuteNonQuery();
        var error = Assert.Throws<InvalidDataException>(() => Preview());
        Assert.Contains("conversation 1, message row 5", error.Message);
        Assert.DoesNotContain("Finished", error.Message);
        Assert.False(Directory.Exists(Destination));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void A_destination_created_after_preview_is_never_replaced()
    {
        Write("SOUL.md", "New");
        var preview = Preview();
        Directory.CreateDirectory(Destination);
        string marker = Path.Join(Destination, "SOUL.md");
        File.WriteAllText(marker, "Existing");
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(preview, Token));
        Assert.Throws<InvalidOperationException>(() => Preview());
        Assert.Equal("Existing", File.ReadAllText(marker));
    }

    [Fact]
    public void Cancellation_has_no_destination_side_effects()
    {
        Write("SOUL.md", "New");
        var preview = Preview();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => HermesMigration.Import(preview, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() =>
            HermesMigration.Preview(Source, Root, "bridge", cancellationToken: cancelled.Token));
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("../bad")]
    [InlineData("CON")]
    [InlineData("")]
    public void Invalid_profile_names_cannot_escape_the_destination(string name)
    {
        Assert.Throws<ArgumentException>(() => HermesMigration.Preview(Source, Root, name, cancellationToken: Token));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Output_inside_source_and_empty_imports_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Preview(Source, Path.Join(Source, "nested"), "bridge", cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(Preview(), Token));
        Assert.False(Directory.Exists(Root));
        Assert.Empty(Directory.GetFileSystemEntries(Source));
    }

    [Fact]
    public void Swapping_a_file_or_directory_for_a_link_after_preview_is_rejected()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symlinks requires a user-specific Windows privilege.");
        Write("SOUL.md", "Expected");
        var preview = Preview();
        string soul = Path.Join(Source, "SOUL.md");
        string outside = Path.Join(_home.FullName, "outside.md");
        File.Move(soul, outside);
        File.CreateSymbolicLink(soul, outside);
        Assert.Throws<UnauthorizedAccessException>(() => HermesMigration.Import(preview, Token));
        File.Delete(soul);
        File.Move(outside, soul);
        Directory.CreateDirectory(Root);
        Directory.CreateSymbolicLink(Path.Join(Root, "profiles"), Source);
        Assert.Throws<UnauthorizedAccessException>(() => HermesMigration.Import(preview, Token));
        Assert.False(Directory.Exists(Path.Join(Source, "bridge")));
    }

    [Fact]
    public void Linked_skill_ancestors_and_database_sidecars_are_rejected()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symlinks requires a user-specific Windows privilege.");
        Write("skills/writing/copyedit/SKILL.md", Guide);
        string writing = Path.Join(Source, "skills", "writing");
        string outside = Path.Join(_home.FullName, "outside");
        Directory.Move(writing, outside);
        Directory.CreateSymbolicLink(writing, outside);
        Assert.Throws<UnauthorizedAccessException>(() => Preview());
        Directory.Delete(writing);
        Write("state.db", "invalid");
        File.CreateSymbolicLink(Path.Join(Source, "state.db-wal"), Path.Join(outside, "missing"));
        Assert.Throws<UnauthorizedAccessException>(() => Preview());
        Assert.False(Directory.Exists(Root));
    }
}
