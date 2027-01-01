namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("", DiffScope.Working, false)]
    [InlineData("working --stat", DiffScope.Working, true)]
    [InlineData("STAGED stat", DiffScope.Staged, true)]
    [InlineData("all", DiffScope.All, false)]
    [InlineData("session --stat", DiffScope.Session, true)]
    public void WorkspaceDiffRecognizesScopeAndStatOnly(string args, DiffScope expected, bool stat)
    {
        var request = WorkspaceDiff.Parse(args);
        Assert.Equal(expected, request.Scope);
        Assert.Equal(stat, request.StatOnly);
        Assert.Empty(request.Paths);
    }

    [Fact]
    public void WorkspaceDiffProtectsQuotedFiltersAndDashPrefixedLiteralPaths()
    {
        var request = WorkspaceDiff.Parse("""staged "file with spaces.md" 'single quotes' escaped\ space.txt -- --stat all""");
        Assert.Equal(DiffScope.Staged, request.Scope);
        Assert.False(request.StatOnly);
        Assert.Equal(["file with spaces.md", "single quotes", "escaped space.txt", "--stat", "all"], request.Paths);
    }

    [Theory]
    [InlineData("--cached")]
    [InlineData("working staged")]
    [InlineData("--")]
    [InlineData("../project/file")]
    [InlineData("src/../../other")]
    [InlineData("src/..\\other")]
    [InlineData("/tmp/outside")]
    [InlineData("C:\\outside")]
    [InlineData("-c")]
    [InlineData("path\nsecond")]
    [InlineData(".git/config")]
    [InlineData(".hermes/profile")]
    [InlineData("-- '")]
    [InlineData("\"\"")]
    public void WorkspaceDiffRejectsAmbiguousAndUnsafeOptions(string args) =>
        Assert.Throws<ArgumentException>(() => WorkspaceDiff.Parse(args));

    [Fact]
    public async Task WorkspaceDiffChecksProjectScopeAndAccessBeforeReadingFiles()
    {
        var session = _host.CreateChat(workspace: _workspace);
        var request = WorkspaceDiff.Parse("session");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.WorkspaceDiffAsync(session.Id, Path.Combine(_workspace, "other"), request, Token));
        Assert.Contains("No retained", await _host.WorkspaceDiffAsync(session.Id, _workspace, request, Token));
        _host.Configure(_host.Settings with { Access = AccessMode.Chat });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.WorkspaceDiffAsync(session.Id, _workspace, request, Token));
        _host.Configure(_host.Settings with { Access = AccessMode.Ask, DisabledToolsets = Toolset.Files });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.WorkspaceDiffAsync(session.Id, _workspace, request, Token));
    }
}
