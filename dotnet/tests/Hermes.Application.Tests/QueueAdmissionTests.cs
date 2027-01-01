using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task PrivateQueueRequiresTheEntireReviewAndCommitsOnlyTheApprovedFirstTitle()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        var store = _host.Store;
        var first = store.EnqueueInput(chat.Id, "first", []);
        var second = store.EnqueueInput(chat.Id, "second", []);
        var third = store.EnqueueInput(chat.Id, "third", []);
        string[] old = [first.Id, second.Id, third.Id];
        string[] current = [first.Id, third.Id, second.Id];
        Task<ChatMessage> Send(string text, string[] order) => _host.SendAsync(chat.Id, text, cancellationToken: Token,
            expectedSettings: _host.Settings, queued: new(first.Id, chat.Model, chat.Workspace, order));

        using var peer = new SessionStore(_profile.SessionsPath, _profile.Name);
        peer.MoveQueuedInput(chat.Id, third.Id, 1, old);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(first.Text, old));
        Assert.Empty(_routes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send("unapproved prompt", current));
        Assert.Empty(_provider.Requests);
        Assert.Empty(peer.Messages(chat.Id));
        Assert.Equal("New chat", peer.Get(chat.Id)!.Title);
        Assert.Equal(current, peer.QueuedInputs(chat.Id).Select(item => item.Id));

        await Send(first.Text, current);
        Assert.Single(_provider.Requests);
        Assert.Equal(current[1..], peer.QueuedInputs(chat.Id).Select(item => item.Id));
        Assert.Equal(first.Text, peer.Get(chat.Id)!.Title);
        Assert.Equal(first.Text, Assert.Single(peer.Messages(chat.Id), row => row.Role == "user").Content);
    }
}
