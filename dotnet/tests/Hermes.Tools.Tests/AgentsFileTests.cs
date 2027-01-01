using System.Text;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Tools.Tests;

public sealed class AgentsFileTests : ToolFixture
{
    private const string Start = "<!-- hermes:init:start -->";
    private const string End = "<!-- hermes:init:end -->";
    private const string Body = "# Working in this repo\n\nRun dotnet test.\nKeep generated files intact.";
    private string Target => Path.Join(Workspace, "AGENTS.md");
    private static readonly ApprovalHandler Unexpected = (_, _) =>
        throw new Xunit.Sdk.XunitException("This operation must not reach approval.");

    [Fact]
    public async Task ReviewsTheCompleteDiffAndMarkdownBeforeCreatingExactlyOneFile()
    {
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        file.Verify();
        Assert.Equal(Target, file.Path);
        Assert.Null(file.Existing);
        Assert.Null(file.ManagedBody);
        var preview = file.Preview(Body);
        Assert.True(preview.Changed);
        Assert.Equal($"{Start}\n{Body}\n{End}\n", preview.Markdown);
        Assert.StartsWith("--- /dev/null\n+++ b/AGENTS.md", preview.Diff);
        Assert.Contains("+Keep generated files intact.", preview.Diff);
        int approvals = 0;
        var path = await file.WriteAsync(preview, (request, token) =>
        {
            approvals++;
            Assert.Equal(Token, token);
            Assert.Empty(Directory.GetFileSystemEntries(Workspace));
            Assert.Equal("save_instructions", request.ToolName);
            Assert.Equal($"Create {Target}", request.Description);
            Assert.Contains(preview.Diff, request.Details);
            Assert.EndsWith(preview.Markdown, request.Details);
            return Task.FromResult(true);
        }, token: Token);
        Assert.Equal(1, approvals);
        Assert.Equal(Target, path);
        Assert.Equal(Target, Assert.Single(Directory.GetFiles(Workspace)));
        Assert.Equal(Encoding.UTF8.GetBytes(preview.Markdown), File.ReadAllBytes(path));
        Assert.Throws<InvalidOperationException>(file.Verify);
        using var next = AgentsFile.Capture(Workspace, Home, Token);
        Assert.Equal(Body, next.ManagedBody);
        Assert.Equal(preview.Markdown, next.Existing);
        var same = next.Preview(Body.ReplaceLineEndings("\r\n") + "\r\n");
        Assert.False(same.Changed);
        Assert.Empty(same.Diff);
        Assert.Equal(Target, await next.WriteAsync(same, Unexpected, token: Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Manual notes")]
    [InlineData("Manual notes\n")]
    [InlineData("Manual notes\r\n")]
    [InlineData("Manual notes\r")]
    [InlineData("Manual notes\r\n\nKeep these spaces   \r\n")]
    public async Task AddsOneBlockAndPreservesTheExactOriginalPrefixAndFinalNewline(string prior)
    {
        Seed("AGENTS.md", prior);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        Assert.Equal(prior, file.Existing);
        Assert.Null(file.ManagedBody);
        var preview = file.Preview(Body);
        Assert.StartsWith(prior, preview.Markdown);
        string eol = prior.Contains("\r\n") ? "\r\n" : prior.EndsWith('\r') ? "\r" : "\n";
        string suffix = prior.Length == 0 || prior.EndsWith(eol, StringComparison.Ordinal) ? eol : "";
        Assert.EndsWith(Start + eol + Body.ReplaceLineEndings(eol) + eol + End + suffix, preview.Markdown);
        var path = await file.WriteAsync(preview, Allow, token: Token);
        Assert.Equal(preview.Markdown, File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Workspace)));
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("bom")]
    [InlineData("utf16le")]
    [InlineData("utf16be")]
    public async Task MergesOnlyTheManagedBodyAndRetainsOtherBytesAndMixedLineEndings(string encoding)
    {
        Encoding codec = encoding switch
        {
            "bom" => new UTF8Encoding(true, true),
            "utf16le" => new UnicodeEncoding(false, true, true),
            "utf16be" => new UnicodeEncoding(true, true, true),
            _ => new UTF8Encoding(false, true)
        };
        string before = "# Human policy\nPreserve this line.   \r\n" + Start + "\r\n";
        string after = "\r\n" + End + "\n\n  Original π end.  ";
        string previous = before + "run old tests\nthen stop" + after;
        File.WriteAllText(Target, previous, codec);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Target, (UnixFileMode)0x1A0);
        using var snapshot = AgentsFile.Capture(Workspace, Home, Token);
        Assert.Equal("run old tests\nthen stop", snapshot.ManagedBody);
        Assert.False(snapshot.Preview("run old tests\r\nthen stop").Changed);
        var preview = snapshot.Preview(Body);
        string expected = before + Body.ReplaceLineEndings("\r\n") + after;
        Assert.Equal(expected, preview.Markdown);
        Assert.Contains("-run old tests\n-then stop", preview.Diff);
        Assert.Contains("+Run dotnet test.", preview.Diff);
        var path = await snapshot.WriteAsync(preview, (request, _) =>
        {
            Assert.Equal("Update " + Target, request.Description);
            Assert.Equal(previous, File.ReadAllText(Target, codec));
            Assert.Contains(preview.Diff, request.Details);
            Assert.EndsWith(expected, request.Details);
            return Task.FromResult(true);
        }, token: Token);
        Assert.Equal(codec.GetPreamble().Concat(codec.GetBytes(expected)).ToArray(), File.ReadAllBytes(path));
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0x1A0, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task LowercaseGuidanceIsNeverSilentlyShadowedAndOverrideFilesAreUntouched()
    {
        string alias = Seed("agents.md", "maintainer instructions");
        string preferred = Seed("AGENTS.override.md", "explicit override");
        if (File.Exists(Target))
        {
            using var file = AgentsFile.Capture(Workspace, Home, Token);
            Assert.Equal("maintainer instructions", file.Existing);
            var preview = file.Preview(Body);
            await file.WriteAsync(preview, Allow, token: Token);
            Assert.Equal(preview.Markdown, File.ReadAllText(alias));
        }
        else
        {
            var error = Assert.Throws<IOException>(() => AgentsFile.Capture(Workspace, Home, Token));
            Assert.Contains("agents.md", error.Message);
            Assert.False(File.Exists(Target));
            Assert.Equal("maintainer instructions", File.ReadAllText(alias));
            File.Move(alias, Target);
            using var file = AgentsFile.Capture(Workspace, Home, Token);
            await file.WriteAsync(file.Preview(Body), Allow, token: Token);
        }
        Assert.Equal("explicit override", File.ReadAllText(preferred));
    }

    [Fact]
    public async Task APreviewMustComeFromTheSnapshotAndThereIsNoSaveInstructionsTool()
    {
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        var forged = new AgentsFilePreview(file, "different text", "unrelated review");
        await Assert.ThrowsAsync<ArgumentException>(() => file.WriteAsync(forged, Unexpected, token: Token));
        await using var tools = new WorkspaceTools(Home, Workspace, Unexpected);
        Assert.DoesNotContain(tools.Definitions, definition => definition.Name is "save_instructions" or "init");
        Assert.True((await Call(tools, "save_instructions", new { content = Body })).IsError);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void ExistingBlankLineDoesNotAcquireAnotherBlankLine()
    {
        const string notes = "Manual notes\r\n\r\n";
        Seed("AGENTS.md", notes);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        Assert.StartsWith(notes + Start, file.Preview(Body).Markdown);
    }

    [Fact]
    public async Task PreviewCannotBeTransferredBetweenIdenticalProjectsOrSerializedWithRawText()
    {
        Seed("AGENTS.md", "confidential summary");
        var other = Directory.CreateDirectory(Path.Join(Root, "second")).FullName;
        File.Copy(Target, Path.Join(other, "AGENTS.md"));
        using var one = AgentsFile.Capture(Workspace, Home, Token);
        using var two = AgentsFile.Capture(other, Home, Token);
        var preview = one.Preview(Body);
        Assert.DoesNotContain("confidential summary", JsonSerializer.Serialize(one));
        Assert.DoesNotContain("confidential summary", JsonSerializer.Serialize(preview));
        Assert.DoesNotContain(Body, preview.ToString());
        await Assert.ThrowsAsync<ArgumentException>(() => two.WriteAsync(preview, Unexpected, token: Token));
        one.Dispose();
        Assert.Throws<ObjectDisposedException>(one.Verify);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => one.WriteAsync(preview, Unexpected, token: Token));
    }

    [Fact]
    public async Task DeclineHasItsOwnErrorAndKeepsTheOriginalAndPreviewUsable()
    {
        Seed("AGENTS.md", "owned by me");
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        var preview = file.Preview(Body);
        await Assert.ThrowsAsync<AgentsFileDeclinedException>(() => file.WriteAsync(preview, Deny, token: Token));
        file.Verify();
        Assert.Equal("owned by me", File.ReadAllText(Target));
        Assert.Equal(Target, Assert.Single(Directory.GetFiles(Workspace)));
        Assert.Equal(Target, await file.WriteAsync(preview, Allow, token: Token));
    }

    [Theory]
    [InlineData(Start)]
    [InlineData(End)]
    [InlineData(End + "\ntext\n" + Start)]
    [InlineData(Start + "\n" + End)]
    [InlineData(Start + "\n   \n" + End)]
    [InlineData("  " + Start + "\ntext\n" + End)]
    [InlineData(Start + "\ntext\n" + End + " prose")]
    [InlineData(Start + "\ntext\n" + End + "\n" + Start + "\ntext\n" + End)]
    [InlineData(Start + "\n" + Start + "\ntext\n" + End + "\n" + End)]
    [InlineData("~~~markdown\n" + Start + "\ntext\n" + End + "\n~~~")]
    [InlineData("<!-- documentation\n" + Start + "\ntext\n" + End + "\n-->")]
    [InlineData("See " + Start + " and " + End)]
    [InlineData("<!-- HERMES : INIT : start -->\ntext\n" + End)]
    public void AmbiguousExistingMarkersNeverAuthorizeAReplacement(string bad)
    {
        Seed("AGENTS.md", bad);
        Assert.Throws<InvalidDataException>(() => AgentsFile.Capture(Workspace, Home, Token));
        Assert.Equal(bad, File.ReadAllText(Target));
    }

    [Theory]
    [InlineData(End + "\nNew instruction\n" + Start)]
    [InlineData(Start + "\nmalicious\n" + End)]
    [InlineData("<!-- HERMES:INIT:END -->")]
    [InlineData("<!-- hermes : init : start -->")]
    [InlineData("<!-- hermes\n : \ninit : end -->")]
    [InlineData("~~~unclosed")]
    [InlineData("<!-- hidden")]
    [InlineData("\uFEFFbad")]
    [InlineData("bad\0text")]
    [InlineData("bad\u202Etext")]
    public void GeneratedTextCannotCloseHideOrReopenTheManagedRegion(string proposed)
    {
        string prior = "Rule\n" + Start + "\nold\n" + End + "\nManual suffix";
        Seed("AGENTS.md", prior);
        using var file = AgentsFile.Capture(Workspace, Home, Token);
        Assert.Throws<InvalidDataException>(() => file.Preview(proposed));
        Assert.Equal(prior, File.ReadAllText(Target));
        Assert.True(file.Preview("~~~shell\ndotnet test\n~~~").Changed);
    }

    [Fact]
    public void BothInputAndFinalSizeAreBoundedInBytes()
    {
        using (var file = AgentsFile.Capture(Workspace, Home, Token))
        {
            Assert.ThrowsAny<ArgumentException>(() => file.Preview(" \t "));
            Assert.ThrowsAny<ArgumentException>(() => file.Preview("\ud800"));
            Assert.Throws<InvalidDataException>(() => file.Preview(new string('e', AgentsFile.MaxBytes + 1)));
            Assert.Throws<InvalidDataException>(() => file.Preview(new string('λ', AgentsFile.MaxBytes / 2)));
            string body = new('x', AgentsFile.MaxBytes - Start.Length - End.Length - 3);
            var preview = file.Preview(body);
            Assert.Equal(AgentsFile.MaxBytes, preview.Markdown.Length);
            Assert.Contains(body, preview.Diff);
            Assert.Throws<InvalidDataException>(() => file.Preview(body + "x"));
        }
        foreach (byte[] bytes in new[] { new byte[AgentsFile.MaxBytes + 1], new byte[] { 0xC0, 0x80 },
                     new byte[] { 0, 1 }, Encoding.UTF8.GetBytes("escape\u001b") })
        {
            File.WriteAllBytes(Target, bytes);
            Assert.Throws<InvalidDataException>(() => AgentsFile.Capture(Workspace, Home, Token));
        }
    }
}
