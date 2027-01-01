using System.Text.Json;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SummaryUsesASecondApprovalAndRecordsItsSeparateModelCall(bool enabled, bool consent)
    {
        _host.Configure(_host.Settings with { RecallSummaries = enabled }, "secret-only-in-memory");
        var old = _host.CreateChat("Earlier decision");
        _host.Store.Append(old.Id, new ChatMessage("user", "Publish the red build on Friday. secret-only-in-memory"));
        var current = _host.CreateChat();
        var approvals = new List<string>();
        var usage = new List<TokenUsage>();
        var args = JsonSerializer.Serialize(new { session_id = old.Id, summarize = true });
        _provider.Respond = (messages, _) => Task.FromResult(messages[^1].Role == "tool"
            ? new ChatMessage("assistant", "Done.")
            : messages[0].Content.StartsWith("Summarize the past conversations", StringComparison.Ordinal)
                ? new ChatMessage("assistant", """{"points":[{"text":"The red build is planned for Friday.","source":1,"quote":"Publish the red build on Friday."}]}""")
                : new ChatMessage("assistant", "", [new ToolCall("recall", "session_search", args)]));
        await _host.SendAsync(current.Id, "Find the release decision.", new(Approve: (request, _) =>
        {
            approvals.Add(request.ToolName);
            if (request.ToolName == "session_search_summary")
            {
                Assert.Contains("Publish the red build", request.Details);
                Assert.DoesNotContain("secret-only-in-memory", request.Details);
                return Task.FromResult(consent);
            }
            return Task.FromResult(true);
        }, Usage: usage.Add), cancellationToken: Token);
        Assert.Equal(enabled ? ["session_search", "session_search_summary"] : new[] { "session_search" }, approvals);
        Assert.Equal(consent ? 3 : 2, _provider.Requests.Count);
        Assert.Equal(_provider.Requests.Count, usage.Count);
        Assert.Equal(15 * usage.Count, _host.Store.Get(current.Id)!.InputTokens);
        var receipt = _host.Store.Messages(current.Id)[^2];
        Assert.DoesNotContain("secret-only-in-memory", receipt.Content);
        if (consent)
        {
            Assert.Empty(_provider.Requests.ElementAt(1).Tools);
            Assert.False(receipt.IsError, receipt.Content);
            Assert.Contains("red build is planned", receipt.Content);
            Assert.Contains("@session:default/" + old.Id, receipt.Content);
        }
        else
        {
            Assert.True(receipt.IsError);
            Assert.DoesNotContain("red build", receipt.Content);
        }
    }

    [Fact]
    public async Task HistoryToolRequiresConsentAndReturnsOnlyRedactedMatchingRows()
    {
        _host.Configure(_host.Settings, "temporary-route-secret");
        var previous = _host.CreateChat("Ship it");
        _host.Store.AppendBatch(previous.Id,
        [
            new ChatMessage("system", "Private notes"),
            new ChatMessage("user", "Check the launch process temporary-route-secret"),
            new ChatMessage("assistant", "Reviewed the process", Reasoning: "Hidden thoughts")
        ]);
        var current = _host.CreateChat();
        RequestTool("session_search", """{"query":"launch process","role_filter":"user","after":"1d"}""");
        await _host.SendAsync(current.Id, "Search first", new(Approve: (_, _) => Task.FromResult(false)), cancellationToken: Token);
        var refused = _host.Store.Messages(current.Id)[^2];
        Assert.True(refused.IsError);
        Assert.DoesNotContain("Check the launch process", refused.Content);
        await _host.SendAsync(current.Id, "Allow search", new(Approve: Allow), cancellationToken: Token);
        var receipt = _host.Store.Messages(current.Id)[^2];
        Assert.False(receipt.IsError, receipt.Content);
        Assert.Contains("Check the launch process", receipt.Content);
        Assert.Contains("@session:default/" + previous.Id, receipt.Content);
        Assert.DoesNotContain("temporary-route-secret", receipt.Content);
        Assert.DoesNotContain("Private notes", receipt.Content);
        Assert.DoesNotContain("Hidden thoughts", receipt.Content);
        var result = _host.Recall(JsonSerializer.SerializeToElement(new { session_id = previous.Id }), Token);
        Assert.False(result.IsError);
        Assert.DoesNotContain("temporary-route-secret", result.Content);
    }
}
