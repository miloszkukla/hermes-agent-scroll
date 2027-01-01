using Hermes.Application;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalReferenceTests
{
    [Fact]
    public async Task TabCyclesWithoutRereadingUntilTheCursorOrInputChanges()
    {
        using var f = new CliFixture();
        Put(f, "main.cs", "first");
        string manual = Put(f, "manual.cs", "second");
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        int calls = 0;
        Task<IReadOnlyList<WorkspaceReferenceSuggestion>> Suggest(string text, int cursor, CancellationToken token)
        {
            calls++;
            return host.SuggestWorkspaceReferencesAsync(null, text, cursor, f.Workspace, token);
        }

        const string prefix = "Compare @file:ma";
        var buffer = new PromptBuffer([], []);
        buffer.Load(prefix + "_old.cs:2-3, please");
        while (buffer.Cursor > prefix.Length)
            buffer.Handle(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false));
        Assert.True(await buffer.CompleteReferenceAsync(Suggest, false, f.Token));
        Assert.Equal("Compare @file:main.cs:2-3, please", buffer.Text);
        Assert.Equal("Compare @file:main.cs".Length, buffer.Cursor);

        File.Delete(manual);
        Assert.True(await buffer.CompleteReferenceAsync(Suggest, false, f.Token));
        Assert.Equal("Compare @file:manual.cs:2-3, please", buffer.Text);
        Assert.True(await buffer.CompleteReferenceAsync(Suggest, true, f.Token));
        Assert.Equal("Compare @file:main.cs:2-3, please", buffer.Text);
        Assert.Equal(1, calls);

        buffer.Handle(new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false));
        Assert.True(await buffer.CompleteReferenceAsync(Suggest, true, f.Token));
        Assert.Equal("Compare @file:main.cs:2-3, please", buffer.Text);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("Check @run", "Check @file:`run book.md`")]
    [InlineData("Show @folder:do", "Show @folder:docs/")]
    public async Task CompletionProducesAnExplicitQuotedFileOrFolder(string typed, string expected)
    {
        using var f = new CliFixture();
        Put(f, "run book.md", "Runbook content");
        Directory.CreateDirectory(Path.Combine(f.Workspace, "docs"));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var buffer = new PromptBuffer([], []);
        buffer.Load(typed);
        Assert.True(await buffer.CompleteReferenceAsync((text, cursor, token) =>
            host.SuggestWorkspaceReferencesAsync(null, text, cursor, f.Workspace, token), false, f.Token));
        Assert.Equal(expected, buffer.Text);
        Assert.Equal(expected.Length, buffer.Cursor);
        Assert.Empty(host.Store.List());
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("/attach @file:private")]
    [InlineData("Ordinary sentence")]
    public async Task OrdinaryInputAndSlashCommandsDoNotInvokeTheWorkspaceReader(string line)
    {
        var buffer = new PromptBuffer([], []);
        buffer.Load(line);
        Assert.False(await buffer.CompleteReferenceAsync((_, _, _) => throw new InvalidOperationException(),
            false, TestContext.Current.CancellationToken));
        Assert.Equal(line, buffer.Text);
    }

    [Fact]
    public async Task CancellationDiscardsCompletedSuggestionsBeforeReplacingThePath()
    {
        var buffer = new PromptBuffer([], []);
        buffer.Load("@file:r");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => buffer.CompleteReferenceAsync((text, cursor, token) =>
        {
            cancel.Cancel();
            return Task.FromResult<IReadOnlyList<WorkspaceReferenceSuggestion>>(
                [new("@file:README.md", "README.md", "file", 0, text.Length)]);
        }, false, cancel.Token));
        Assert.Equal("@file:r", buffer.Text);
    }
}
