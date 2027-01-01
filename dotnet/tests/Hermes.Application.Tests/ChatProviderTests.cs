using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task ChangingProfileEndpointCannotForwardExistingConversationOrInheritedBranch()
    {
        var old = _host.Settings;
        var a = _host.CreateChat();
        var b = _host.CreateChat();
        await _host.SendAsync(a.Id, "first", cancellationToken: Token);
        await _host.SendAsync(b.Id, "private to b", cancellationToken: Token);
        _routes.Clear();
        _provider.Requests.Clear();
        _host.Configure(old with { BaseUrl = "https://new.example/v1", Protocol = ProviderKind.Responses, Model = "other" });
        var choice = _host.ReviewProvider(a.Id);
        Assert.True(choice.NeedsConfirmation);
        Assert.Equal("http://localhost:11434", choice.PreviousOrigin);
        Assert.Equal("other", choice.SuggestedModel);
        Assert.Throws<InvalidOperationException>(() => _host.ChooseChatModel(choice, "other"));
        _host.ChooseChatModel(choice, "other", confirmProvider: true);
        var branch = _host.Store.Branch(b.Id);
        using var second = new AgentHost(_profile, options => { _routes.Enqueue(options); return _provider; });
        foreach (var id in new[] { b.Id, branch.Id })
        {
            var count = _host.Store.Messages(id).Count;
            Assert.True(second.ReviewProvider(id).NeedsConfirmation);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                second.SendAsync(id, "Stop", cancellationToken: Token, modelOverride: "other"));
            Assert.Contains("provider", error.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.LearnAsync(id, new(Approve: Allow), token: Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.CompressAsync(id, token: Token));
            await second.CompressAsync(id, previewOnly: true, token: Token);
            Assert.Equal(count, second.Store.Messages(id).Count);
        }
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
        await second.SendAsync(a.Id, "Now approved", cancellationToken: Token);
        var route = Assert.Single(_routes);
        Assert.Equal("other", route.Model);
        Assert.Equal(ProviderKind.Responses, route.Kind);
        Assert.Equal("https://new.example/v1", route.BaseUrl);
        Assert.DoesNotContain(_provider.Requests.Single().Messages, m => m.Content == "private to b");
        _host.Configure(old);
        Assert.False(_host.ReviewProvider(b.Id).NeedsConfirmation);
        Assert.True(_host.ReviewProvider(a.Id).NeedsConfirmation);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("protocol")]
    [InlineData("variable")]
    public async Task ProviderReviewIsBoundToTheSpecificRouteAndModel(string kind)
    {
        var chat = _host.CreateChat();
        await _host.SendAsync(chat.Id, "Start", cancellationToken: Token);
        var original = _host.Settings;
        _host.ConfigureTemporary(original with { BaseUrl = original.BaseUrl + "/" });
        Assert.False(_host.ReviewProvider(chat.Id).NeedsConfirmation);
        var changed = kind switch
        {
            "path" => original with { BaseUrl = "http://localhost:11434/another/v1" },
            "protocol" => original with { Protocol = ProviderKind.Responses },
            _ => original with { KeyVariable = "HERMES_EXAMPLE_KEY" }
        };
        _host.ConfigureTemporary(changed);
        var label = _host.ReviewProvider(chat.Id);
        Assert.True(label.NeedsConfirmation);
        _host.ConfigureTemporary(original);
        Assert.Throws<InvalidOperationException>(() => _host.ChooseChatModel(label, "unsafe", true));
        _host.ConfigureTemporary(changed);
        _host.Store.SetModel(chat.Id, "a concurrent choice");
        Assert.Throws<InvalidOperationException>(() => _host.ChooseChatModel(label, "unsafe", true));
        Assert.Equal("a concurrent choice", _host.Store.Get(chat.Id)!.Model);
        Assert.True(_host.ReviewProvider(chat.Id).NeedsConfirmation);
    }

    [Fact]
    public async Task UnknownProvenanceRequiresAChoiceBeforeHistoricalDataCanBeSent()
    {
        var imported = _host.Store.Create("Imported", model: "custom");
        var empty = _host.ReviewProvider(imported.Id);
        Assert.False(empty.NeedsConfirmation);
        _host.Store.Append(imported.Id, new("user", "Private old history"));
        Assert.Throws<InvalidOperationException>(() => _host.ChooseChatModel(empty, "local"));
        var choice = _host.ReviewProvider(imported.Id);
        Assert.Null(choice.PreviousOrigin);
        Assert.True(choice.NeedsConfirmation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(imported.Id, "Next", cancellationToken: Token));
        Assert.Empty(_provider.Requests);
        _host.ChooseChatModel(choice, "local", true);
        await _host.SendAsync(imported.Id, "Next", cancellationToken: Token);
        Assert.Contains(_provider.Requests.Single().Messages, m => m.Role == "user" && m.Content.Contains("Private old history"));
        Assert.False(_host.ReviewProvider(imported.Id).NeedsConfirmation);
    }

    [Fact]
    public async Task DisabledOrSharedConversationCannotBeRebound()
    {
        var shared = _host.Store.Create("Shared", apiManaged: true);
        var closed = _host.CreateChat();
        _host.Store.Archive(closed.Id, true);
        foreach (var id in new[] { shared.Id, closed.Id })
        {
            var review = _host.ReviewProvider(id);
            Assert.Throws<InvalidOperationException>(() => _host.ChooseChatModel(review, "changed", true));
        }
        var active = _host.CreateChat();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = async (_, ct) =>
        {
            entered.SetResult();
            await finish.Task.WaitAsync(ct);
            return new("assistant", "Done");
        };
        var running = _host.SendAsync(active.Id, "One owner", cancellationToken: Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Throws<IOException>(() => _host.ChooseChatModel(_host.ReviewProvider(active.Id), "another", true));
            using var observer = new AgentHost(_profile);
            Assert.True(observer.ChatInUse(active.Id));
            Assert.Throws<IOException>(() => observer.ArchiveChat(active.Id, true));
            Assert.False(observer.Store.Get(active.Id)!.Archived);
        }
        finally { finish.TrySetResult(); }
        await running;
        Assert.False(_host.ChatInUse(active.Id));
        _host.ArchiveChat(active.Id, true);
        Assert.True(_host.Store.Get(active.Id)!.Archived);
    }
}
