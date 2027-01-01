using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("/undo", null, -1, false)]
    [InlineData("/UNDO", "  5 ", -5, false)]
    [InlineData("/rewind", "", null, false)]
    [InlineData("/rewind", "1", 1, false)]
    [InlineData("/rewind", "fork  2", 2, true)]
    [InlineData("/rewind", "FORK 23", 23, true)]
    public void RewindSyntaxSeparatesNewestRelativeCountFromOldestRelativeNumber(
        string command, string? rest, int? number, bool fork) =>
        Assert.Equal(new RewindCommand(number, fork), RewindCommand.Parse(command, rest));

    [Theory]
    [InlineData("/undo", "0")]
    [InlineData("/undo", "-3")]
    [InlineData("/undo", "fork 3")]
    [InlineData("/undo", "8 2")]
    [InlineData("/undo", "2147483648")]
    [InlineData("/rewind", "fork")]
    [InlineData("/rewind", "fork 0")]
    [InlineData("/rewind", "fork +1")]
    [InlineData("/rewind", "0")]
    [InlineData("/rewind", "prompt 3")]
    [InlineData("/rollback", "2")]
    public void RewindSyntaxRejectsInvalidCountsAndUnknownVerbs(string command, string rest) =>
        Assert.Throws<ArgumentException>(() => RewindCommand.Parse(command, rest));

    [Fact]
    public async Task RewindRetainsDestinationAndEditorAndCannotRunAnActiveChatTwice()
    {
        var source = _host.CreateChat();
        _host.Store.SaveDraft(source.Id, "Older pending text");
        using var release = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = async (_, token) =>
        {
            started.TrySetResult();
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, release.Token);
            try { await Task.Delay(TimeSpan.FromSeconds(30), wait.Token); }
            catch (OperationCanceledException) when (release.IsCancellationRequested) { }
            return new("assistant", "Done");
        };
        var running = _host.SendAsync(source.Id, "Current turn", cancellationToken: Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8), Token);
        try
        {
            var selection = _host.Store.SelectPrompt(source.Id, -1, Token);
            Assert.Throws<IOException>(() => _host.BranchForRewind(selection, "Do not send"));
            Assert.Single(_host.Store.List());
        }
        finally { release.Cancel(); await running; }
        _provider.Requests.Clear();
        _host.Configure(_host.Settings with { BaseUrl = "https://new.invalid/v1", Model = "other" });
        var item = _host.Store.SelectPrompt(source.Id, 1, Token);
        var (draft, input) = _host.BranchForRewind(item, item.Message.Content);
        Assert.Null(input);
        Assert.Equal("Current turn", draft.Draft);
        Assert.Equal("Older pending text", _host.Store.Get(source.Id)!.Draft);
        Assert.True(_host.ReviewProvider(draft.Id).NeedsConfirmation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(draft.Id, "never", cancellationToken: Token));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task RewindEditRequiresANewApprovalBoundToTheChildAndSingleUse()
    {
        var source = _host.CreateChat(workspace: _workspace);
        string file = Path.Combine(_workspace, "status.md");
        await File.WriteAllTextAsync(file, "first", Token);
        var prompt = _host.Store.Append(source.Id, new("user", "Check status"));
        var selection = _host.Store.SelectPromptBySequence(source.Id, prompt.Sequence, Token);
        var review = await _host.ReviewWorkspaceInputAsync(source.Id, "Read @file:status.md", null, null, Allow, Token);
        Assert.NotNull(review);
        await File.WriteAllTextAsync(file, "changed", Token);
        var (child, input) = _host.BranchForRewind(selection, review: review);
        Assert.NotNull(input);
        Assert.Contains("first", input.Message);
        Assert.DoesNotContain("changed", input.Message);
        Assert.Throws<InvalidOperationException>(() => _host.BranchForRewind(selection, review: review));
        await _host.SendAsync(child.Id, input.Message, new TurnCallbacks { WorkspaceInput = input }, cancellationToken: Token);
        var request = Assert.Single(_provider.Requests);
        Assert.Equal(input.Message, request.Messages.Last(m => m.Role == "user").Content);
        Assert.Single(_host.Store.Messages(source.Id));
        Assert.Equal(2, _host.Store.List().Count);
    }
}
