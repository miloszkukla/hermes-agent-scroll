using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task PeerUsesOnlyTheSuppliedConversationAndNeverPersistsItsMessages()
    {
        const string key = "temporary-provider-credential";
        _profile.SaveIdentity("private identity", null);
        _host.ConfigureTemporary(_host.Settings with { Instructions = "private instructions", Workspace = _workspace }, key);
        var original = _host.Settings;
        _host.RememberSession("unrelated");
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", $"Answer {key}", Reasoning: "internal"));
        var result = await _host.ReplyToPeerAsync([new("user", "One"), new("assistant", "Two"), new("user", $"Three {key}")], Token, original);
        Assert.StartsWith("Answer", result);
        Assert.DoesNotContain(key, result);
        Assert.DoesNotContain("internal", result);
        var request = Assert.Single(_provider.Requests);
        Assert.Empty(request.Tools);
        Assert.Equal(["user", "assistant", "user"], request.Messages.Select(m => m.Role));
        Assert.DoesNotContain(request.Messages, m => m.Content.Contains(key) || m.Content.Contains("private"));
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task PeerRejectsContextChangesAndMessagesCarryingInstructionsOrTools()
    {
        var original = _host.Settings;
        _host.ConfigureTemporary(original with { Model = "other" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ReplyToPeerAsync([new("user", "Q")], Token, original));
        foreach (var invalid in new ChatMessage[]
        {
            new("system", "one"), new("tool", "two"), new("assistant", "three", ToolCalls: [new("id", "terminal", "{}")]),
            new("user", "four", Attachments: [new("test", "text/plain", "YQ==")]), new("assistant", "five", Reasoning: "hidden"),
            new("user", new string('A', 524289))
        })
            await Assert.ThrowsAsync<ArgumentException>(() => _host.ReplyToPeerAsync([invalid, new("user", "Q")], Token));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task PeerDoesNotExecuteProviderToolCallsOrIgnoreCancellation()
    {
        RequestTool("write_file", """{"path":"file","content":"text"}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ReplyToPeerAsync([new("user", "Q")], Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ReplyToPeerAsync([new("user", "Q")], new(true)));
        Assert.Empty(Assert.Single(_provider.Requests).Tools);
        Assert.Empty(_host.Store.List());
    }
}
