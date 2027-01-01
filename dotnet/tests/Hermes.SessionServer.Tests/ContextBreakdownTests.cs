using Hermes.Context;
using Hermes.Gateway;

namespace Hermes.SessionServer.Tests;

public sealed class ContextBreakdownTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOnlyReportCountsOnlyToolsAvailableToThatWorkspace(bool workspace)
    {
        await using var api = new LocalApi();
        await File.WriteAllTextAsync(Path.Combine(api.Workspace, "AGENTS.md"), "private-project", Token);
        await File.WriteAllTextAsync(Path.Combine(api.Host.Profile.Home, "SOUL.md"), "private-persona", Token);
        await api.StartAsync(enableWorkspace: workspace);
        await using var client = await api.ConnectAsync();
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var cold = await client.ContextBreakdownAsync(id, Token);
        Assert.True(cold.HasBudgetDetails);
        Assert.True(cold.PromptEstimated);
        Assert.True(cold.ContextEstimated);
        Assert.Equal("local_estimate", cold.ContextSource);
        Assert.Equal(api.Host.Settings.ContextWindow, cold.ContextMax);
        Assert.Equal(cold.ContextMax - api.Host.Settings.OutputTokens, cold.InputWindow);
        Assert.Equal(workspace ? 6 : 0, cold.ToolCount);
        Assert.Equal(0, cold.VisibleMessages);
        Assert.Empty(api.Host.Store.Messages(id));
        Assert.Empty(api.Provider.Calls);
        var events = new Events(client);
        await client.SubmitAsync(id, "private-question", cancellationToken: Token);
        await events.NextAsync("message.complete");
        var model = Assert.Single(api.Provider.Calls);
        var warm = await client.ContextBreakdownAsync(id, Token);
        Assert.False(warm.PromptEstimated);
        Assert.Equal(model.Tools.Count, warm.ToolCount);
        Assert.Equal(ContextCompressor.EstimateTools(model.Tools), warm.ToolTokens);
        Assert.Equal(warm.EstimatedTotal, warm.Categories.Sum(c => c.Tokens));
        Assert.True(warm.ContextUsed > cold.ContextUsed);
        Assert.Equal(warm.InputWindow - warm.ContextUsed, warm.Headroom);
        Assert.DoesNotContain(warm.Categories, c => c.Id is "memory" or "rules" or "skills" or "mcp");
        var wire = await client.RequestAsync("session.context_breakdown",
            new { session_id = id, profile = client.ProfileId }, Token);
        Assert.True(wire.TryGetProperty("budget", out _));
        foreach (var secret in new[] { "private-", api.Workspace, api.Host.Profile.Home, LocalApi.Token, "Hello world." })
            Assert.DoesNotContain(secret, wire.GetRawText());
        await client.ReconnectAsync(Token);
        var reread = await client.ContextBreakdownAsync(id, Token);
        Assert.Equal(warm.EstimatedTotal, reread.EstimatedTotal);
        Assert.Equal(warm.Categories.ToArray(), reread.Categories.ToArray());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task PrivateMovedAndUnregisteredSessionsAndForeignProfilesStayInaccessible()
    {
        await using var api = new LocalApi();
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var chat = await client.CreateAsync(cancellationToken: Token);
        var privateChat = api.Host.CreateChat("private");
        var workspaceChat = api.Registry.Create("workspace", null, api.Workspace, "gui", null, null);
        foreach (var id in new[] { privateChat.Id, workspaceChat.Id, "unknown" })
        {
            var failure = await Assert.ThrowsAsync<GatewayRpcException>(() => client.ContextBreakdownAsync(id, Token));
            Assert.Equal("not_found", failure.Message);
        }
        var other = await Assert.ThrowsAsync<GatewayRpcException>(() =>
            client.RequestAsync("session.context_breakdown", new { session_id = chat.Id, profile = "other" }, Token));
        Assert.Equal("profile_mismatch", other.Message);
        foreach (object invalid in new object[] { new { }, new { session_id = false }, new { session_id = " " },
            new { session_id = chat.Id, cwd = api.Workspace }, new { session_id = chat.Id, tools = true } })
        {
            var failure = await Assert.ThrowsAsync<GatewayRpcException>(() =>
                client.RequestAsync("session.context_breakdown", invalid, Token));
            Assert.Equal("invalid_params", failure.Message);
        }
        api.Host.Store.SetWorkspace(chat.Id, api.Workspace);
        var moved = await Assert.ThrowsAsync<GatewayRpcException>(() => client.ContextBreakdownAsync(chat.Id, Token));
        Assert.Equal("not_found", moved.Message);
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task CanonicalMeterClampsAtCapacityAndNativeReportReflectsCompaction()
    {
        await using var api = new LocalApi();
        api.Host.Configure(api.Host.Settings with { ContextWindow = 4096, OutputTokens = 512 });
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var id = api.Registry.Create("oversized").Id;
        var prefix = api.Host.Store.Append(id, new("system", "fixed"));
        api.Host.Store.Append(id, new("user", new string('界', 7000)));
        var reply = api.Host.Store.Append(id, new("assistant", "response"));
        api.Host.Store.Append(id, new("user", "tail"));
        var full = await client.ContextBreakdownAsync(id, Token);
        Assert.True(full.ContextUsed > full.ContextMax);
        Assert.True(full.ThresholdReached);
        Assert.True(full.OverBudget);
        Assert.Equal(0, full.Headroom);
        await client.RequestAsync("client.capabilities", new { server_requests = true }, Token);
        var wire = await client.RequestAsync("session.context_breakdown", new { session_id = id }, Token);
        Assert.Equal(["categories", "context_estimated", "context_max", "context_percent", "context_source",
            "context_used", "estimated_total", "model"], wire.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(4096, wire.GetProperty("context_used").GetInt32());
        Assert.Equal(100, wire.GetProperty("context_percent").GetInt32());
        Assert.Equal(full.EstimatedTotal, wire.GetProperty("estimated_total").GetInt32());
        Assert.False((await client.ContextBreakdownAsync(id, Token)).HasBudgetDetails);
        api.Host.Store.Compact(id, reply.Sequence, new("user", "summary"), prefix.Sequence);
        await client.ReconnectAsync(Token);
        var compact = await client.ContextBreakdownAsync(id, Token);
        Assert.True(compact.HasBudgetDetails);
        Assert.False(compact.OverBudget);
        Assert.False(compact.ThresholdReached);
        Assert.Equal(1, compact.Compressions);
        Assert.Equal(2, compact.CompactedMessages);
        Assert.True(compact.EstimatedTotal < full.EstimatedTotal);
        Assert.Equal(4, api.Host.Store.Messages(id).Count);
        Assert.Empty(api.Provider.Calls);
    }

    [Fact]
    public async Task InFlightContextExcludesUncommittedInputAndDoesNotInterruptTheProvider()
    {
        await using var api = new LocalApi();
        api.Provider.Script = async call =>
        {
            call.Delta("partial");
            await Task.Delay(Timeout.Infinite, call.Token);
            throw new InvalidOperationException();
        };
        await api.StartAsync();
        await using var client = await api.ConnectAsync();
        var id = (await client.CreateAsync(cancellationToken: Token)).Id;
        var events = new Events(client);
        await client.SubmitAsync(id, "first", cancellationToken: Token);
        await events.NextAsync("message.delta");
        var before = await client.ContextBreakdownAsync(id, Token);
        var queued = await client.SubmitAsync(id, new string('a', 10000), cancellationToken: Token);
        var after = await client.ContextBreakdownAsync(id, Token);
        Assert.Equal(before.EstimatedTotal, after.EstimatedTotal);
        Assert.Equal(before.ActiveMessages, after.ActiveMessages);
        Assert.False(Assert.Single(api.Provider.Calls).Token.IsCancellationRequested);
        await client.CancelAsync(queued, Token);
        await client.InterruptAsync(id, Token);
        Assert.True((await events.NextAsync("message.complete")).IsQueueSettlement);
        Assert.Equal("interrupted", (await events.NextAsync("message.complete")).Payload.GetProperty("status").GetString());
    }
}
