using Hermes.Messaging;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task UsageInMessagingIsBoundToOneSessionAndSender()
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider);
        var message = new IncomingMessage("slack", "workspace/bot", "alice", "general", "thread", "event1", "Hello", false, true);
        string first = await bot.CreateAsync(message, Token);
        await bot.RespondAsync(first, message, Token);
        var stats = await bot.UsageAsync(first, message, Token);
        Assert.Equal(15, stats.InputTokens);
        Assert.Equal(5, stats.OutputTokens);
        Assert.Equal(1, stats.Requests);
        var fresh = await bot.CreateAsync(message, Token);
        Assert.Equal(0, (await bot.UsageAsync(fresh, message, Token)).InputTokens);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => bot.UsageAsync(first, message with { SenderId = "bob" }, Token));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => bot.UsageAsync(first, message with { ThreadId = "other" }, Token));
        Assert.Empty(_host.Store.List());
        Assert.Single(_provider.Requests);
    }
}
