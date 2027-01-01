using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class WorkspaceTests : ToolFixture
{
    [Fact]
    public async Task ToolAvailabilityAlsoControlsDispatch()
    {
        var none = new WorkspaceTools(Home, null);
        var readOnly = new WorkspaceTools(Home, Workspace);
        var full = new WorkspaceTools(Home, Workspace, Allow, supportsVision: true);
        Assert.DoesNotContain(none.Definitions, d => d.Name is "read_file" or "search_files" or "vision_analyze");
        Assert.DoesNotContain(readOnly.Definitions, d => d.Name is "terminal" or "write_file" or "patch" or "memory" or "skill_manage");
        Assert.Contains(full.Definitions, d => d.Name == "vision_analyze");
        Assert.Equal(full.Definitions.Count, full.Definitions.Select(d => d.Name).Distinct().Count());
        foreach (var definition in full.Definitions)
        {
            var schema = JsonSerializer.Deserialize<JsonElement>(definition.ParametersJson);
            Assert.Equal("object", schema.GetProperty("type").GetString());
            foreach (var required in schema.GetProperty("required").EnumerateArray())
                Assert.True(schema.GetProperty("properties").TryGetProperty(required.GetString()!, out _));
        }
        Assert.True((await Call(readOnly, "write_file", new { path = "test.md", content = "new" })).IsError);
        Assert.True((await Call(none, "read_file", new { path = "." })).IsError);
        Assert.False(File.Exists(Path.Join(Workspace, "test.md")));
        Assert.False(Directory.Exists(Home));
    }

    [Theory]
    [InlineData("{}x")]
    [InlineData("[1]")]
    [InlineData("null")]
    [InlineData("""{"path":"file.md","path":"other.md","content":"new"}""")]
    [InlineData("""{"path":"file.md","content":null}""")]
    public async Task InvalidCallsNeverReachApproval(string json)
    {
        var tools = new WorkspaceTools(Home, Workspace, (_, _) => throw new Xunit.Sdk.XunitException("Unexpected approval"));
        var result = await tools.ExecuteAsync(new ToolCall("id", "write_file", json), Token);
        Assert.True(result.IsError);
    }

    [Fact]
    public async Task ReadPaginationSupportsPartialTailAndACompleteReceipt()
    {
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var other = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("day.md", "first\nsecond\nthird\n");
        var first = await Run(tools, "read_file", new { path, limit = 1 });
        Assert.Equal("1|first\n", first.GetProperty("content").GetString());
        Assert.Equal(2, first.GetProperty("next_offset").GetInt32());
        Assert.Equal(3, first.GetProperty("total_lines").GetInt32());
        var write = new { path, content = "all" };
        Assert.True((await Call(tools, "write_file", write)).IsError);
        var last = await Run(tools, "read_file", new { path, offset = -2 });
        Assert.Equal("2|second\n3|third\n", last.GetProperty("content").GetString());
        Assert.True((await Call(other, "write_file", write)).IsError);
        var change = await Run(tools, "write_file", write);
        Assert.True(change.GetProperty("verified").GetBoolean());
        Assert.Equal("all", File.ReadAllText(path));
    }

    [Fact]
    public async Task ApprovalSeesExactWriteAndDeniedWriteDoesNotCreateFolders()
    {
        ApprovalRequest? seen = null;
        var tools = new WorkspaceTools(Home, Workspace, (request, _) =>
        {
            seen = request;
            return Task.FromResult(false);
        });
        var args = new { path = "child/notes.md", content = "approved?\n" };
        Assert.True((await Call(tools, "write_file", args)).IsError);
        Assert.NotNull(seen);
        Assert.Equal("write_file", seen.ToolName);
        Assert.Contains("child/notes.md", seen.Description);
        Assert.Contains("+approved?", seen.Details);
        Assert.False(Directory.Exists(Path.Join(Workspace, "child")));
        var allowed = new WorkspaceTools(Home, Workspace, Allow);
        var result = await Run(allowed, "write_file", args);
        Assert.True(result.GetProperty("dirs_created").GetBoolean());
        Assert.Equal(args.content, File.ReadAllText(Path.Join(Workspace, args.path)));
    }

    [Fact]
    public async Task ConcurrentEditDuringApprovalWinsOverStaleToolChanges()
    {
        var path = Seed("test.md", "current");
        var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            File.WriteAllText(path, "new user edit");
            return Task.FromResult(true);
        });
        await Run(tools, "read_file", new { path });
        var result = await Call(tools, "write_file", new { path, content = "stale" });
        Assert.True(result.IsError);
        Assert.Contains("changed", result.Content);
        Assert.Equal("new user edit", File.ReadAllText(path));
    }

    [Fact]
    public async Task PatchKeepsTheOriginalEncodingLineEndingsAndExecutableBit()
    {
        var path = Seed("code.sh", "");
        File.WriteAllText(path, "first\r\nline\r\nline\r\n", new UTF8Encoding(true));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var ambiguous = await Call(tools, "patch", new { path, old_string = "line", new_string = "changed" });
        Assert.True(ambiguous.IsError);
        var result = await Run(tools, "patch", new { path, old_string = "line\n", new_string = "changed\n", replace_all = true });
        Assert.Contains("+changed", result.GetProperty("diff").GetString());
        Assert.Equal("first\r\nchanged\r\nchanged\r\n", File.ReadAllText(path));
        Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task UnauthorizedFilesStayOutOfListsAndSearches()
    {
        var tools = new WorkspaceTools(Home, Root, Allow);
        Directory.CreateDirectory(Home);
        var sibling = Path.Join(Root, "profiles", "other");
        Directory.CreateDirectory(sibling);
        foreach (var path in new[] { Path.Join(Home, "data.md"), Path.Join(sibling, "record.md"), Seed(".env.local", "hidden"), Seed("server.pem", "hidden") })
        {
            File.WriteAllText(path, "hidden");
            Assert.True((await Call(tools, "read_file", new { path })).IsError);
        }
        Seed("normal.md", "visible");
        var list = await Run(tools, "read_file", new { path = "workspace" });
        var entry = Assert.Single(list.GetProperty("entries").EnumerateArray());
        Assert.Equal("normal.md", entry.GetProperty("name").GetString());
        var results = await Run(tools, "search_files", new { pattern = "hidden" });
        Assert.Equal(0, results.GetProperty("total_count").GetInt32());
        var restricted = new WorkspaceTools(Home, Workspace, Allow);
        Assert.True((await Call(restricted, "read_file", new { path = "../profiles/other/record.md" })).IsError);
        Assert.True((await Call(restricted, "write_file", new { path = "../outside.md", content = "no" })).IsError);
        Assert.False(File.Exists(Path.Join(Root, "outside.md")));
    }

    [Fact]
    public async Task SelectingAnEntireProfileOrOneOfItsSubfoldersCannotExposeStoredData()
    {
        var sibling = Path.Join(Root, "profiles", "other");
        foreach (var profile in new[] { Home, sibling })
        {
            var folder = Directory.CreateDirectory(Path.Join(profile, "data"));
            var file = Path.Join(folder.FullName, "private.md");
            File.WriteAllText(file, "personal");
            foreach (var workspace in new[] { profile, folder.FullName })
            {
                var tools = new WorkspaceTools(Home + Path.DirectorySeparatorChar, workspace, Allow);
                Assert.True((await Call(tools, "read_file", new { path = file })).IsError);
                Assert.True((await Call(tools, "search_files", new { pattern = "personal" })).IsError);
                Assert.True((await Call(tools, "write_file", new { path = "another.md", content = "new" })).IsError);
            }
        }
    }

    [Fact]
    public async Task SubstitutingASymlinkWhileWaitingForApprovalDoesNotRedirectTheWrite()
    {
        if (OperatingSystem.IsWindows())
            return;
        var folder = Directory.CreateDirectory(Path.Join(Workspace, "sub"));
        var tools = new WorkspaceTools(Home, Workspace, (_, _) =>
        {
            folder.Delete();
            Directory.CreateSymbolicLink(folder.FullName, Root);
            return Task.FromResult(true);
        });
        var result = await Call(tools, "write_file", new { path = "sub/notes.md", content = "new" });
        Assert.True(result.IsError);
        Assert.False(File.Exists(Path.Join(Root, "notes.md")));
    }

    [Fact]
    public async Task UnixLinksAndSpecialFilesAreRefusedWithoutBlocking()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var path = Seed("ordinary.md", "ordinary");
        File.CreateSymbolicLink(Path.Join(Workspace, "symlink"), path);
        Directory.CreateSymbolicLink(Path.Join(Workspace, "outside"), Root);
        File.CreateSymbolicLink(Path.Join(Workspace, "dangling"), Path.Join(Root, "missing"));
        foreach (var cmd in new[] { new[] { "ln", path, "hardlink" }, new[] { "mkfifo", "fifo" } })
        {
            var start = new ProcessStartInfo(cmd[0], cmd.Skip(1)) { WorkingDirectory = Workspace, UseShellExecute = false };
            using var child = Process.Start(start)!;
            await child.WaitForExitAsync(Token);
            Assert.Equal(0, child.ExitCode);
        }
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        foreach (var name in new[] { "symlink", "outside/other.md", "dangling", "hardlink", "fifo" })
        {
            var result = await Call(tools, "read_file", new { path = name }).WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.True(result.IsError);
            Assert.True((await Call(tools, "write_file", new { path = name, content = "no" })).IsError);
        }
        Assert.False(File.Exists(Path.Join(Root, "other.md")));
        Assert.Equal("ordinary", File.ReadAllText(path));
    }

    [Fact]
    public async Task ReadAndSearchRedactBeforeMatching()
    {
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("config.md", "password=secret-example-value\n");
        var read = await Run(tools, "read_file", new { path });
        Assert.DoesNotContain("secret-example-value", read.GetProperty("content").GetString());
        Assert.True((await Call(tools, "write_file", new { path, content = "redacted" })).IsError);
        var search = await Run(tools, "search_files", new { pattern = "secret-example-value" });
        Assert.Equal(0, search.GetProperty("total_count").GetInt32());
    }

    [Fact]
    public async Task SourceCodeKeepsOrdinaryAssignmentsWhileMaskingLiteralCredentials()
    {
        var path = Seed("Example.cs", "CancellationToken token = default;\nvar api_key = \"sensitive-example\";\n");
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var read = await Run(tools, "read_file", new { path });
        var content = read.GetProperty("content").GetString();
        Assert.Contains("CancellationToken token = default;", content);
        Assert.DoesNotContain("sensitive-example", content);
        var search = await Run(tools, "search_files", new { pattern = "sensitive-example" });
        Assert.Equal(0, search.GetProperty("total_count").GetInt32());
        var patch = await Run(tools, "patch", new { path, old_string = "var api_key", new_string = "string api_key" });
        Assert.DoesNotContain("sensitive-example", patch.GetProperty("diff").GetString());
    }

    [Fact]
    public async Task OverlappingSearchWindowsIncludePreviousAndFollowingLinesAcrossPages()
    {
        Seed("readme.md", "hit 1\r\nhit 2\nhit 3\nhit 4\r\nhit 5\n");
        var tools = new WorkspaceTools(Home, Workspace);
        var results = await Run(tools, "search_files", new { pattern = "hit", context = 2, offset = 2 });
        var matches = results.GetProperty("matches");
        Assert.Equal("1|hit 1\n2|hit 2\n3|hit 3\n4|hit 4\n5|hit 5", matches[0].GetProperty("content").GetString());
        Assert.Equal("3|hit 3\n4|hit 4\n5|hit 5", matches[2].GetProperty("content").GetString());
    }

    [Fact]
    public async Task SearchReturnsLineNumbersCountsAndFilteredFileNames()
    {
        Seed("src/sample.cs", "a\nb1\nc\nb2");
        Seed("src/other.md", "b3");
        Seed("obj/skip.cs", "b4");
        Seed(".gitignore", "excluded/\n*.temp\n");
        Seed("excluded/skip.cs", "b5");
        Seed("cache.temp", "b6");
        var tools = new WorkspaceTools(Home, Workspace);
        var hits = await Run(tools, "search_files", new { pattern = "b[0-9]", file_glob = "*.cs", context = 1 });
        Assert.Equal(2, hits.GetProperty("total_count").GetInt32());
        var item = hits.GetProperty("matches")[0];
        Assert.Equal("src/sample.cs", item.GetProperty("path").GetString());
        Assert.Equal(2, item.GetProperty("line").GetInt32());
        Assert.Equal("1|a\n2|b1\n3|c", item.GetProperty("content").GetString());
        var page = await Run(tools, "search_files", new { pattern = "b[0-9]", file_glob = "*.cs", offset = 1, limit = 1 });
        Assert.Equal(4, Assert.Single(page.GetProperty("matches").EnumerateArray()).GetProperty("line").GetInt32());
        var counts = await Run(tools, "search_files", new { pattern = "b[0-9]", output_mode = "count" });
        Assert.Equal(2, counts.GetProperty("counts").GetProperty("src/sample.cs").GetInt32());
        Assert.Equal(2, counts.GetProperty("total_count").GetInt32());
        var files = await Run(tools, "search_files", new { target = "files", pattern = "**/*.cs" });
        Assert.Equal("src/sample.cs", Assert.Single(files.GetProperty("files").EnumerateArray()).GetString());
        Assert.True((await Call(tools, "search_files", new { pattern = "[" })).IsError);
    }
}
