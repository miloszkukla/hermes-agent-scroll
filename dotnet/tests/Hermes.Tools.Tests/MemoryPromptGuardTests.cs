namespace Hermes.Tools.Tests;

public sealed class MemoryPromptGuardTests : ToolFixture
{
    private string Notes(string name)
    {
        Directory.CreateDirectory(Path.Combine(Home, "memories"));
        return Path.Combine(Home, "memories", name);
    }

    [Theory]
    [InlineData("memory", "MEMORY.md", MemoryStore.MemoryLimit)]
    [InlineData("user", "USER.md", MemoryStore.UserLimit)]
    public void PromptPreservesExternalNotesUpToTwiceTheNormalAllowance(string target, string filename, int limit)
    {
        var path = Notes(filename);
        var memory = new MemoryStore(Home);
        var diagnostics = new List<string>();
        var usual = new string('a', limit);
        File.WriteAllText(path, usual);
        Assert.EndsWith(usual, memory.PromptBlock(target, diagnostics.Add));
        Assert.Empty(diagnostics);
        var larger = string.Concat(Enumerable.Repeat("😀", 2 * limit));
        File.WriteAllText(path, larger);
        Assert.EndsWith(larger, memory.PromptBlock(target, diagnostics.Add));
        Assert.Contains("Included", Assert.Single(diagnostics));
        diagnostics.Clear();
        File.WriteAllText(path, larger + "x");
        Assert.Empty(memory.PromptBlock(target, diagnostics.Add));
        Assert.Contains("Skipped", Assert.Single(diagnostics));
        Assert.DoesNotContain("😀", diagnostics[0]);
        Assert.Equal(larger + "x", Assert.Single(memory.Read(target)));
    }

    [Fact]
    public void PromptReadHasAnIndependentByteLimitAndNeverHidesExplicitDecodingErrors()
    {
        var path = Notes("MEMORY.md");
        var memory = new MemoryStore(Home);
        var diagnostics = new List<string>();
        File.WriteAllText(path, new string(' ', 32 * 1024) + "Sensitive payload.");
        Assert.Empty(memory.PromptBlock("memory", diagnostics.Add));
        Assert.Contains("32 KiB", Assert.Single(diagnostics));
        Assert.DoesNotContain("Sensitive", diagnostics[0]);
        Assert.Equal("Sensitive payload.", Assert.Single(memory.Read("memory")));
        diagnostics.Clear();
        File.WriteAllBytes(path, [0xff, 0x00, 0xff]);
        Assert.Empty(memory.PromptBlock("memory", diagnostics.Add));
        Assert.Contains("UTF-8", Assert.Single(diagnostics));
        Assert.Throws<InvalidDataException>(() => memory.Read("memory"));
    }

    [Fact]
    public async Task ABlockedNoteFileHasNoEffectOnOtherNotesOrExplicitWriteChecks()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Notes("MEMORY.md");
        var external = Path.Combine(Root, "unrelated.md");
        File.WriteAllText(external, "Never include this private note.");
        File.CreateSymbolicLink(path, external);
        File.WriteAllText(Notes("USER.md"), "Use a concise style.");
        using var tools = new WorkspaceTools(Home, null);
        var diagnostics = new List<string>();
        var result = tools.BuildSystemPrompt(true, false, diagnostics.Add);
        Assert.DoesNotContain("private note", result);
        Assert.Contains("Use a concise style.", result);
        Assert.DoesNotContain(Root, Assert.Single(diagnostics));
        Assert.Throws<UnauthorizedAccessException>(() => tools.Memory.Read("memory"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            tools.Memory.UpdateAsync("memory", [new("add", "Example")], Token));
        Assert.Equal("Never include this private note.", File.ReadAllText(external));
    }
}
