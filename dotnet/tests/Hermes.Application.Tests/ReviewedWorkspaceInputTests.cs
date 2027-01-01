using Hermes.Context;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string ReferencePrompt = "Check @file:notes.md";

    private string WriteReference(string contents = "original release note")
    {
        var path = Path.Combine(_workspace, "notes.md");
        File.WriteAllText(path, contents);
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkspaceInputFreezesTheExactReviewAndConsumesItOnce(bool existing)
    {
        var path = WriteReference("approved note containing @file:private.md");
        var chat = existing ? _host.CreateChat(workspace: _workspace) : null;
        ApprovalRequest? seen = null;
        const string prefix = "A guide mentions @file:missing.md\n\n";
        var review = await _host.ReviewWorkspaceInputAsync(chat?.Id, ReferencePrompt, _workspace, "local", (request, _) =>
        {
            seen = request;
            File.WriteAllText(path, "replacement");
            return Task.FromResult(true);
        }, Token, prefix: prefix);
        Assert.NotNull(review);
        Assert.NotNull(seen);
        Assert.Contains("http://localhost:11434", seen.Details);
        Assert.Contains("Model   local", seen.Details);
        Assert.EndsWith(review.Message, seen.Details);
        Assert.StartsWith(prefix + ReferencePrompt + AttachedContext.Marker, review.Message);
        Assert.Contains("approved note containing @file:private.md", review.Message);
        Assert.Empty(_provider.Requests);
        chat ??= _host.CreateChat(workspace: _workspace);
        _host.RememberSession(chat.Id);
        var callbacks = new TurnCallbacks { WorkspaceInput = review };
        await _host.SendAsync(chat.Id, review.Message, callbacks, cancellationToken: Token);
        Assert.Equal(review.Message, Assert.Single(_provider.Requests).Messages[^1].Content);
        Assert.Equal(review.Message, _host.Store.Messages(chat.Id).Single(row => row.Role == "user").Content);
        Assert.DoesNotContain("Attached", _host.Store.Get(chat.Id)!.Title);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(chat.Id, review.Message, callbacks, cancellationToken: Token));
        Assert.Single(_provider.Requests);
    }

    [Fact]
    public async Task DeniedWorkspaceInputDoesNotCreateAConversationOrSendToTheModel()
    {
        WriteReference();
        Assert.Null(await _host.ReviewWorkspaceInputAsync(null, ReferencePrompt, _workspace, null,
            (_, _) => Task.FromResult(false), Token));
        Assert.Empty(_host.Store.List());
        Assert.Empty(_provider.Requests);
        var chat = _host.CreateChat(workspace: _workspace);
        await _host.SendAsync(chat.Id, ReferencePrompt, cancellationToken: Token);
        Assert.Equal(ReferencePrompt, Assert.Single(_provider.Requests).Messages[^1].Content);
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("chat")]
    [InlineData("model")]
    [InlineData("text")]
    [InlineData("route")]
    [InlineData("secret")]
    [InlineData("unattended")]
    public async Task AlteredWorkspaceApprovalCannotBeUsedForAnotherSend(string change)
    {
        WriteReference();
        var original = _host.CreateChat(workspace: _workspace);
        var review = await _host.ReviewWorkspaceInputAsync(change == "workspace" ? null : original.Id,
            ReferencePrompt, _workspace, null, Allow, Token);
        Assert.NotNull(review);
        var chat = change switch
        {
            "workspace" => _host.CreateChat(workspace: _root.FullName),
            "chat" => _host.CreateChat(workspace: _workspace),
            _ => original
        };
        if (change == "route") _host.Configure(_host.Settings with { BaseUrl = "https://other.invalid/v1" });
        if (change == "secret") _host.ConfigureTemporary(_host.Settings, "session-key-after-review");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.SendAsync(chat.Id, change == "text" ? review.Message + "..." : review.Message,
                new TurnCallbacks { WorkspaceInput = review }, cancellationToken: Token, unattended: change == "unattended",
                modelOverride: change == "model" ? "another" : null));
        Assert.Empty(_host.Store.Messages(chat.Id));
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedRouteDuringWorkspacePreviewDiscardsApproval(bool anotherClient)
    {
        WriteReference();
        var chat = _host.CreateChat(workspace: _workspace);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _host.ReviewWorkspaceInputAsync(chat.Id, ReferencePrompt, null, null, (_, _) =>
            {
                var changed = _host.Settings with { BaseUrl = "http://localhost:7921/api" };
                if (anotherClient) _profile.Save(changed);
                else _host.ConfigureTemporary(changed);
                return Task.FromResult(true);
            }, Token));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.Messages(chat.Id));
    }

    [Theory]
    [InlineData("fixture-private-value-1234567")]
    [InlineData("hidden\u200bitem")]
    [InlineData("overwritten\u001b[0m")]
    public async Task SavedWorkspaceRetryRejectsContentItCannotDisplayFaithfully(string unsafeValue)
    {
        var chat = _host.CreateChat(workspace: _workspace);
        _host.ConfigureTemporary(_host.Settings, "fixture-private-value-1234567");
        var text = ReferencePrompt + AttachedContext.Marker + unsafeValue;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _host.ReviewWorkspaceInputAsync(chat.Id, text, null, null,
                (_, _) => throw new InvalidOperationException("Unexpected approval."), Token, saved: true));
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task ApprovedWorkspaceRetryClonesThePrefixAndNeverReopensTheFile()
    {
        var path = WriteReference();
        var chat = _host.CreateChat(workspace: _workspace);
        await _host.SendAsync(chat.Id, "before", cancellationToken: Token);
        var approved = await _host.ReviewWorkspaceInputAsync(chat.Id, ReferencePrompt, null, null, Allow, Token);
        Assert.NotNull(approved);
        await _host.SendAsync(chat.Id, approved.Message, new TurnCallbacks { WorkspaceInput = approved }, cancellationToken: Token);
        File.Delete(path);
        var last = _host.Store.Messages(chat.Id).Last(m => m.Role == "user");
        var retry = await _host.ReviewWorkspaceInputAsync(chat.Id, last.Content, null, null, (request, _) =>
        {
            Assert.EndsWith(last.Content, request.Details);
            return Task.FromResult(true);
        }, Token, saved: true);
        Assert.NotNull(retry);
        Assert.Throws<InvalidOperationException>(() =>
            _host.BranchForReviewedRetry(chat.Id, last with { Sequence = 0 }, retry));
        Assert.Single(_host.Store.List());
        var (branch, input) = _host.BranchForReviewedRetry(chat.Id, last, retry);
        Assert.Throws<InvalidOperationException>(() => _host.BranchForReviewedRetry(chat.Id, last, retry));
        Assert.Equal(2, _host.Store.List().Count);
        Assert.Equal(chat.Id, branch.ParentId);
        Assert.Equal("before", Assert.Single(_host.Store.Messages(branch.Id), m => m.Role == "user").Content);
        await _host.SendAsync(branch.Id, input.Message, new TurnCallbacks { WorkspaceInput = input }, cancellationToken: Token);
        Assert.Equal(last.Content, _provider.Requests.Last().Messages[^1].Content);
        Assert.Contains("original release note", input.Message);
    }
}
