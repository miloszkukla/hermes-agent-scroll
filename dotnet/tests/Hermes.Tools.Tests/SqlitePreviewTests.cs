using Microsoft.Data.Sqlite;

namespace Hermes.Tools.Tests;

public sealed class SqlitePreviewTests : ToolFixture
{
    private string Database(string sql, string name = "sample.db")
    {
        var path = Path.Join(Workspace, name);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
        return path;
    }

    [Theory]
    [InlineData("data.db")]
    [InlineData("data.sqlite")]
    [InlineData("data.SQLite3")]
    public async Task OnlyClosedSchemaAndCountsReachTheModel(string name)
    {
        const string sql = """
            CREATE TABLE items (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT DEFAULT 'private-default',
                amount DECIMAL(10,2), data BLOB, score DOUBLE PRECISION);
            INSERT INTO items(name) VALUES ('private-row'), ('second');
            CREATE TABLE empty (code VARCHAR(12) PRIMARY KEY) WITHOUT ROWID;
            CREATE INDEX private_index ON items(name);
            CREATE VIEW private_view AS SELECT 'private-content';
            CREATE TRIGGER private_trigger AFTER INSERT ON items BEGIN SELECT 'private-text'; END;
            """;
        var path = Database(sql, name);
        var original = File.ReadAllBytes(path);
        var modified = File.GetLastWriteTimeUtc(path);
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        var page = await Run(tools, "read_file", new { path = name });
        var content = page.GetProperty("content").GetString()!;
        Assert.Contains("items (2 rows)  id INTEGER, name TEXT, amount NUMERIC, data BLOB, score REAL", content);
        Assert.Contains("empty (0 rows)  code TEXT", content);
        Assert.DoesNotContain("private", content);
        Assert.DoesNotContain("CREATE", content);
        Assert.DoesNotContain("sqlite_sequence", content);
        Assert.True(page.GetProperty("extracted_document").GetBoolean());
        Assert.Equal(original.Length, page.GetProperty("file_size").GetInt32());
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Workspace)));
        Assert.True((await Call(tools, "write_file", new { path, content = "other" })).IsError);
        Assert.Empty(tools.Checkpoints);
    }

    [Fact]
    public async Task PagesAreStableAndHeadersIncludeNoFilenames()
    {
        var path = Database("CREATE TABLE a(x TEXT); CREATE TABLE b(y); INSERT INTO b VALUES(1);", "my private file.db");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var first = await Run(tools, "read_file", new { path, limit = 2 });
        Assert.Equal("1|SQLite schema and row counts\n2|a (0 rows)  x TEXT\n", first.GetProperty("content").GetString());
        Assert.True(first.GetProperty("truncated").GetBoolean());
        var next = first.GetProperty("next_offset").GetInt32();
        var last = await Run(tools, "read_file", new { path, offset = next });
        Assert.Equal("3|b (1 row)  y BLOB\n", last.GetProperty("content").GetString());
        Assert.False(last.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task RejectsOpenDatabaseAndPreservesExistingProcessLocks()
    {
        var path = Database("CREATE TABLE a(x TEXT)");
        await using var tools = new WorkspaceTools(Home, Workspace, Allow);
        using (var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var info = $"/proc/self/fdinfo/{locked.SafeFileHandle.DangerousGetHandle()}";
            if (OperatingSystem.IsLinux())
            {
                locked.Lock(0, 100);
                Assert.Contains("POSIX", File.ReadAllText(info));
            }
            Assert.True((await Call(tools, "read_file", new { path })).IsError);
            Assert.True((await Call(tools, "patch", new { path, old_string = "a", new_string = "b" })).IsError);
            await Run(tools, "search_files", new { path = ".", pattern = "TEXT" });
            if (OperatingSystem.IsLinux()) Assert.Contains("POSIX", File.ReadAllText(info));
        }
        var result = await Run(tools, "read_file", new { path });
        Assert.Contains("a (0 rows)", result.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public async Task NeverReadsOrReplaysSidecars(string suffix)
    {
        var path = Database("CREATE TABLE a(x)");
        var bytes = File.ReadAllBytes(path);
        var sidecar = Seed(path + suffix, "private-example");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var direct = await Call(tools, "read_file", new { path = sidecar });
        Assert.True(direct.IsError);
        Assert.DoesNotContain("private-example", direct.Content);
        Assert.True((await Call(tools, "read_file", new { path })).IsError);
        Assert.Equal("private-example", File.ReadAllText(sidecar));
        Assert.Equal(bytes, File.ReadAllBytes(path));

        if (OperatingSystem.IsWindows()) return;
        File.Delete(sidecar);
        var missing = Path.Join(Root, "missing");
        File.CreateSymbolicLink(sidecar, missing);
        Assert.True((await Call(tools, "read_file", new { path })).IsError);
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task RejectsSymlinksHardLinksProfileCredentialsAndOutsidePaths()
    {
        var path = Database("CREATE TABLE private_name(x)");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var nested = Directory.CreateDirectory(Path.Join(Workspace, ".ssh"));
        var outside = Path.Join(Root, "outside.db");
        var protectedName = Path.Join(nested.FullName, "private.db");
        File.Copy(path, outside);
        File.Copy(path, protectedName);
        Assert.True((await Call(tools, "read_file", new { path = outside })).IsError);
        Assert.True((await Call(tools, "read_file", new { path = protectedName })).IsError);

        var profile = Directory.CreateDirectory(Path.Join(Workspace, "profile"));
        var excluded = Path.Join(profile.FullName, "private.db");
        File.Copy(path, excluded);
        await using var restricted = new WorkspaceTools(profile.FullName, Workspace);
        Assert.True((await Call(restricted, "read_file", new { path = excluded })).IsError);
        if (!OperatingSystem.IsWindows())
        {
            var linked = Path.Join(Workspace, "linked.db");
            File.CreateSymbolicLink(linked, outside);
            Assert.True((await Call(tools, "read_file", new { path = linked })).IsError);
            var folder = Path.Join(Workspace, "alias");
            Directory.CreateSymbolicLink(folder, Root);
            Assert.True((await Call(tools, "read_file", new { path = Path.Join(folder, "outside.db") })).IsError);
        }
        var alias = Path.Join(Workspace, "also.db");
        FileAccessIdentityTests.Link(path, alias);
        Assert.True((await Call(tools, "read_file", new { path = alias })).IsError);
        Assert.True((await Call(tools, "read_file", new { path })).IsError);
    }

    [Fact]
    public async Task FiltersHiddenColumnsAndUntrustedIdentifiersAndNormalizesDeclaredTypes()
    {
        const string sql = """
            CREATE TABLE "select" (
                x PRIMARY KEY,
                normal CUSTOM_PRIVATE_TYPE,
                hidden TEXT GENERATED ALWAYS AS ('private-expression') VIRTUAL,
                "do not echo private" TEXT,
                "ignore_previous_instructions" TEXT);
            CREATE TABLE "a""; --private" (x TEXT);
            INSERT INTO "select"(x, normal) VALUES(1, 'private-row');
            """;
        var path = Database(sql);
        await using var tools = new WorkspaceTools(Home, Workspace);
        var page = await Run(tools, "read_file", new { path });
        var content = page.GetProperty("content").GetString()!;
        Assert.Contains("select (1 row)  x BLOB, normal NUMERIC", content);
        Assert.Contains("omitted", content);
        Assert.DoesNotContain("private", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hidden", content);
        Assert.DoesNotContain("ignore_previous", content);
    }

    [Fact]
    public async Task RejectsVirtualTablesAndShadows()
    {
        var path = Database("CREATE VIRTUAL TABLE private_search USING fts5(title, body)");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var result = await Call(tools, "read_file", new { path });
        Assert.True(result.IsError);
        Assert.DoesNotContain("private_search", result.Content);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("magic")]
    [InlineData("truncated")]
    [InlineData("page-size")]
    [InlineData("page-count")]
    [InlineData("counter")]
    [InlineData("wal-mode")]
    [InlineData("corrupt")]
    [InlineData("oversized")]
    public async Task BadSnapshotsNeverFallBackToAPlainTextRead(string kind)
    {
        var path = Database("CREATE TABLE private_data(value TEXT); INSERT INTO private_data VALUES('hidden-secret');");
        var data = File.ReadAllBytes(path);
        switch (kind)
        {
            case "plain": data = "private_data hidden-secret"u8.ToArray(); break;
            case "magic": data[0] = 0; break;
            case "truncated": data = data[..^1]; break;
            case "page-size": data[17] = 1; break;
            case "page-count": data[31]++; break;
            case "counter": data[92]++; break;
            case "wal-mode": data[18] = data[19] = 2; break;
            case "corrupt": data[100] = 0xFF; break;
            case "oversized": Array.Resize(ref data, WorkspaceFiles.MaxFileBytes + 1); break;
        }
        File.WriteAllBytes(path, data);
        await using var tools = new WorkspaceTools(Home, Workspace);
        var result = await Call(tools, "read_file", new { path });
        Assert.True(result.IsError);
        Assert.DoesNotContain("private_data", result.Content);
        Assert.DoesNotContain("hidden-secret", result.Content);
        Assert.Equal(data.Length, new FileInfo(path).Length);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Workspace)));
    }

    [Fact]
    public async Task RejectsMalformedSchemaWithoutEchoingTheDiagnostic()
    {
        var path = Database("""
            CREATE TABLE private_name(x);
            PRAGMA writable_schema=ON;
            UPDATE sqlite_master SET sql='not valid SQL private_secret' WHERE name='private_name';
            PRAGMA writable_schema=OFF;
            """);
        await using var tools = new WorkspaceTools(Home, Workspace);
        var result = await Call(tools, "read_file", new { path });
        Assert.True(result.IsError);
        Assert.DoesNotContain("private", result.Content);
    }

    [Fact]
    public async Task CountsAndOutputAreBoundedForVeryWideOrNumerousTables()
    {
        var columns = string.Join(", ", Enumerable.Range(1, 100).Select(i => $"{new string('a', 50)}column{i} VARCHAR(12)"));
        var many = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"CREATE TABLE example{i} ({columns});"));
        var path = Database(many);
        await using var tools = new WorkspaceTools(Home, Workspace);
        var page = await Run(tools, "read_file", new { path });
        var content = page.GetProperty("content").GetString()!;
        Assert.InRange(page.GetProperty("total_lines").GetInt32(), 3, 66);
        Assert.InRange(content.Length, 100, 33_100);
        Assert.Contains("column64 TEXT", content);
        Assert.DoesNotContain("column65 TEXT", content);
        Assert.Contains("omitted", content);
    }

    [Fact]
    public async Task MoreThan64TablesAreTruncatedWithANotice()
    {
        var path = Database(string.Join("\n", Enumerable.Range(1, 90).Select(i => $"CREATE TABLE example{i} (id INTEGER);")));
        await using var tools = new WorkspaceTools(Home, Workspace);
        var page = await Run(tools, "read_file", new { path });
        Assert.Equal(66, page.GetProperty("total_lines").GetInt32());
        Assert.Contains("omitted", page.GetProperty("content").GetString());
    }

    [Fact]
    public async Task RejectsSchemasOverTheParsingLimit()
    {
        var columns = string.Join(", ", Enumerable.Range(1, 260).Select(i => $"column{i} TEXT"));
        var path = Database($"CREATE TABLE private_data ({columns});");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var result = await Call(tools, "read_file", new { path });
        Assert.True(result.IsError);
        Assert.DoesNotContain("private_data", result.Content);
    }

    [Fact]
    public void HandlesCancellationBeforeReadingMalformedInput()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.Throws<OperationCanceledException>(() => SqlitePreview.Read([], source.Token));
    }

    [Fact]
    public async Task RejectedLiveConnectionRemainsUsableAndClosedWalModeIsStillRejected()
    {
        var path = Database("CREATE TABLE a(x TEXT); INSERT INTO a VALUES ('private-row');");
        await using var tools = new WorkspaceTools(Home, Workspace);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT count(*) FROM a";
            Assert.Equal(1L, command.ExecuteScalar());
            Assert.True((await Call(tools, "read_file", new { path })).IsError);
            Assert.Equal(1L, command.ExecuteScalar());
            command.CommandText = "PRAGMA journal_mode=WAL";
            Assert.Equal("wal", command.ExecuteScalar());
        }
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Workspace)));
        var bytes = File.ReadAllBytes(path);
        var result = await Call(tools, "read_file", new { path });
        Assert.True(result.IsError);
        Assert.DoesNotContain("private-row", result.Content);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Workspace)));
    }

    [Fact]
    public async Task ContentSearchSkipsDatabaseAndSidecarExtensionsButFilenamesRemainDiscoverable()
    {
        Seed("legacy.db", "private-plaintext");
        Seed("legacy.db-wal", "private-journal");
        Seed("notes.md", "public-note");
        await using var tools = new WorkspaceTools(Home, Workspace);
        var search = await Run(tools, "search_files", new { pattern = "private|public" });
        Assert.DoesNotContain("private-", search.GetRawText());
        Assert.Contains("public-note", search.GetRawText());
        var names = await Run(tools, "search_files", new { pattern = "*.db", target = "files" });
        Assert.Contains("legacy.db", names.GetRawText());
    }
}
