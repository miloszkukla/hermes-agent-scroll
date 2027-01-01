using Hermes.Context;

namespace Hermes.Application.Tests;

public sealed partial class WorkspaceReferencesTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesRefs-");
    private readonly AgentHost _host;
    private readonly string _id, _workspace;
    private int _providerCalls;

    public WorkspaceReferencesTests()
    {
        _workspace = _root.CreateSubdirectory("work").FullName;
        _host = new(new Profile(_root.FullName), _ =>
        {
            _providerCalls++;
            throw new InvalidOperationException("No provider should be used here.");
        });
        _host.ConfigureTemporary(new Preferences { Model = "local" });
        _id = _host.CreateChat(workspace: _workspace).Id;
    }

    public void Dispose()
    {
        _host.Dispose();
        _root.Delete(true);
    }

    private string Put(string name, string content = "visible text")
    {
        var path = Path.Combine(_workspace, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task<WorkspaceReferencePreview> Preview(string text) =>
        Assert.IsType<WorkspaceReferencePreview>(await _host.PreviewWorkspaceReferencesAsync(_id, text, token: Token));

    private Task<IReadOnlyList<WorkspaceReferenceSuggestion>> Suggest(string text, int? caret = null) =>
        _host.SuggestWorkspaceReferencesAsync(_id, text, caret ?? text.Length, token: Token);

    [Theory]
    [InlineData("ordinary chat @name")]
    [InlineData("name@file:addr.example @@person")]
    [InlineData("https://example.test/@folder:images")]
    [InlineData(@"Use \@file:test to refer to the syntax.")]
    [InlineData("Example @file: and @folder: without values")]
    [InlineData("@git:3 @diff @staged @url:https://example.test @plugin:some-text")]
    [InlineData("_@folder:photos a@file:docs /@folder:src")]
    [InlineData("@File:any @Folder:another")]
    public async Task PlainTextAndUnsupportedPrefixesNeverTriggerARead(string text)
    {
        Assert.False(WorkspaceReferences.HasReferences(text));
        Assert.Null(await _host.PreviewWorkspaceReferencesAsync(null, text, token: Token));
    }

    [Theory]
    [InlineData("'")]
    [InlineData("\"")]
    [InlineData("`")]
    public async Task QuotedRangesPreserveSourceTextAndAreIncludedInTheExactApproval(string quote)
    {
        var path = Put("src/My File.cs", "first\r\nsecond\r\nthird\nfourth");
        var raw = $"Read (@file:{quote}src/My File.cs{quote}:2-3), then check @file:src/test(one).cs:1.";
        Put("src/test(one).cs", "line one\nline two");
        Assert.True(WorkspaceReferences.HasReferences(raw));
        var preview = await Preview(raw);
        Assert.Equal(_workspace, preview.Workspace);
        Assert.Equal(_id, preview.SessionId);
        Assert.Equal(raw, preview.Original);
        Assert.Equal(raw + "\n\n" + preview.AttachedContext, preview.Expanded);
        Assert.InRange(preview.EstimatedTokens, 1, 200);
        Assert.Null(preview.Warning);
        Assert.Equal("workspace_references", preview.Request.ToolName);
        Assert.Contains("local workspace", preview.Request.Description);
        Assert.Contains(_workspace, preview.Request.Details);
        Assert.EndsWith(preview.Expanded, preview.Request.Details);
        Assert.DoesNotContain(_workspace, preview.Expanded);
        Assert.DoesNotContain("fourth", preview.Expanded);
        Assert.DoesNotContain("line two", preview.Expanded);
        Assert.Equal(new WorkspaceReference("file", "src/My File.cs", 2, 3, "second\r\nthird\n"), preview.References[0]);
        Assert.Equal(new WorkspaceReference("file", "src/test(one).cs", 1, 1, "line one\n"), preview.References[1]);
        var expected = preview.Expanded;
        File.WriteAllText(path, "changed");
        var mutable = Assert.IsAssignableFrom<IList<WorkspaceReference>>(preview.References);
        Assert.Throws<NotSupportedException>(() => mutable[0] = mutable[1]);
        Assert.Equal(expected, preview.Expanded);
        Assert.Empty(_host.Store.Messages(_id));
        Assert.Equal(0, _providerCalls);
    }

    [Fact]
    public async Task TrailingProsePunctuationRetainsBalancedFilenameCharacters()
    {
        Put("docs/review(one).txt");
        var preview = await Preview("Compare (@file:docs/review(one).txt)... and [@folder:docs], please.");
        Assert.Equal("docs/review(one).txt", preview.References[0].Path);
        Assert.Equal("docs", preview.References[1].Path);
    }

    [Fact]
    public async Task NestedReferencesAreInertAndSourceFencesCannotCloseTheQuote()
    {
        const string contents = "```\n@file:private.txt\n````";
        Put("guide.md", contents);
        Put("private.txt", "not selected");
        var preview = await Preview("Look at @file:guide.md");
        Assert.Equal(contents, Assert.Single(preview.References).Text);
        Assert.Contains("`````\n" + contents + "\n`````", preview.AttachedContext);
        Assert.DoesNotContain("not selected", preview.Expanded);
    }

    [Fact]
    public async Task ExpandedMessagesCannotTriggerNestedReadsOrSuggestions()
    {
        Put("guide.txt", "Example @file:private.txt");
        Put("private.txt", "never requested");
        var preview = await Preview("Read @file:guide.txt");
        Assert.True(AttachedContext.IsExpanded(preview.Expanded));
        Assert.Equal(preview.Original, AttachedContext.Original(preview.Expanded));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview(preview.Expanded));
        int caret = preview.Expanded.IndexOf("private.txt", StringComparison.Ordinal) + 2;
        Assert.Empty(await Suggest(preview.Expanded, caret));
        Assert.Equal(preview.Expanded, (await Preview(AttachedContext.Original(preview.Expanded))).Expanded);
    }

    [Fact]
    public async Task DraftIsExplicitAndAStoredChatCannotBeRedirected()
    {
        Put("a.md", "chat content");
        var draft = _root.CreateSubdirectory("draft").FullName;
        File.WriteAllText(Path.Combine(draft, "a.md"), "draft content");
        _host.ConfigureTemporary(_host.Settings with { Workspace = draft, Access = AccessMode.Chat, DisabledToolsets = Toolset.Files });
        var preview = await _host.PreviewWorkspaceReferencesAsync(_id, "@file:a.md", draft, Token);
        Assert.Equal("chat content", Assert.Single(preview!.References).Text);
        var other = await _host.PreviewWorkspaceReferencesAsync(null, "@file:a.md", draft, Token);
        Assert.Null(other!.SessionId);
        Assert.Equal("draft content", Assert.Single(other.References).Text);
        Assert.Equal("@file:a.md", Assert.Single(await _host.SuggestWorkspaceReferencesAsync(null, "@file:", 6, draft, Token)).Text);
        var missing = _host.CreateChat().Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.PreviewWorkspaceReferencesAsync(null, "@file:a.md", token: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.PreviewWorkspaceReferencesAsync(missing, "@file:a.md", draft, Token));
        Assert.Empty(await _host.SuggestWorkspaceReferencesAsync(missing, "@file:", 6, draft, Token));
        Assert.Empty(_host.Store.Messages(_id));
        Assert.Equal(0, _providerCalls);
    }

    [Fact]
    public async Task UnknownSharedAndArchivedSessionsCannotExposeWorkspaceNames()
    {
        Put("secret-plan.md");
        var shared = _host.Store.Create("Shared", _workspace, apiManaged: true);
        _host.ArchiveChat(_id, true);
        foreach (var id in new[] { "missing", shared.Id, _id })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _host.PreviewWorkspaceReferencesAsync(id, "@file:secret-plan.md", _workspace, Token));
            Assert.Empty(await _host.SuggestWorkspaceReferencesAsync(id, "@file:", 6, _workspace, Token));
        }
    }

    [Fact]
    public async Task CancellationPreventsListingAndReading()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.PreviewWorkspaceReferencesAsync(_id, "@folder:.", token: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.SuggestWorkspaceReferencesAsync(_id, "@", 1, token: cts.Token));
    }
}
