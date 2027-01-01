using Hermes.Core;

namespace Hermes.Cli.Tests;

public sealed class FileHistoryCommandTests
{
    private static void RequestPatch(CliFixture f)
    {
        f.Answer = (request, _) => Task.FromResult(request.Messages.Last().Role == "tool"
            ? new ChatMessage("assistant", "Saved.")
            : new ChatMessage("assistant", "", [new("change", "patch",
                """{"path":"Daily Log.md","old_string":"original line","new_string":"updated line"}""")]));
    }

    [Theory]
    [InlineData("y", true)]
    [InlineData("n", false)]
    public async Task EarlierFileCopyRequiresSeparateApprovalAndStaysLocal(string answer, bool approved)
    {
        using var f = new CliFixture();
        RequestPatch(f);
        string file = Path.Combine(f.Workspace, "Daily Log.md");
        string copy = Path.Combine(f.Workspace, "Earlier Copy.md");
        const string initial = "original line\r\noperator note\r\n";
        await File.WriteAllTextAsync(file, initial, f.Token);
        var result = await f.RunWith($"""
            edit
            y
            /file-history Daily Log.md
            /checkpoint-diff latest Daily Log.md
            /checkpoint-diff --before latest Daily Log.md
            /checkpoint-diff --after latest Daily Log.md
            /save-version latest Daily Log.md --as Earlier Copy.md
            {answer}
            /quit
            """, true, "chat", "--yes");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("edited  Daily Log.md", result.Out);
        Assert.Contains("--- a/Daily Log.md", result.Out);
        Assert.Contains("-original line\n+updated line", result.Out);
        Assert.Contains("original line\noperator note", result.Out);
        Assert.Contains("updated line\noperator note", result.Out);
        Assert.Contains("save_version", result.Error);
        Assert.Equal("updated line\r\noperator note\r\n", await File.ReadAllTextAsync(file, f.Token));
        Assert.Equal(approved, File.Exists(copy));
        if (approved) Assert.Equal(initial, await File.ReadAllTextAsync(copy, f.Token));
        Assert.Equal(2, f.Requests.Count);
        Assert.DoesNotContain("Earlier Copy.md", (await f.Ok("sessions", "show", "latest")).Out);
    }

    [Fact]
    public async Task FileCommandsRejectMissingVersionsUnsafePathsAndExistingDestinations()
    {
        using var f = new CliFixture();
        RequestPatch(f);
        string file = Path.Combine(f.Workspace, "Daily Log.md");
        string copy = Path.Combine(f.Workspace, "previous.md");
        await File.WriteAllTextAsync(file, "original line", f.Token);
        await File.WriteAllTextAsync(copy, "existing", f.Token);
        var result = await f.RunWith("""
            edit
            y
            /save-version latest Daily Log.md --as previous.md
            /save-version latest Daily Log.md --as ../escape.md
            /checkpoint-diff missing Daily Log.md
            /save-version latest Daily Log.md
            /quit
            """, true, "chat");
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("cannot be overwritten", result.Out + result.Error);
        Assert.Contains("No matching file version", result.Error);
        Assert.Contains("Use /save-version", result.Error);
        Assert.DoesNotContain("save_version", result.Error);
        Assert.False(File.Exists(Path.Combine(f.Root, "escape.md")));
        Assert.Equal("existing", await File.ReadAllTextAsync(copy, f.Token));
        Assert.Equal("updated line", await File.ReadAllTextAsync(file, f.Token));
        var resumed = await f.RunWith("/file-history\n/quit\n", true, "chat", "-r", "latest");
        Assert.Contains("No matching file edits", resumed.Out);
        Assert.Equal(2, f.Requests.Count);
    }
}
