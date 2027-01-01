using Hermes.Core;
using Hermes.Messaging;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessagingPauseProtectsTheOperatorProfileAndKeepsLocalReportsAvailable(bool global)
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider, read: _ => null,
            isPaused: () => _host.Pause.IsPaused);
        var input = Incoming("existing question");
        string session = await bot.CreateAsync(input, Token);
        await bot.RespondAsync(session, input, Token);
        using var store = MessagingStore(input);
        var history = store.Messages(session);
        _host.Pause.Engage("private investigation", global);
        Assert.Equal(MessagingHost.PausedReply, await bot.RespondAsync(session, input with { Text = "held" }, Token));
        await Assert.ThrowsAsync<DispatchPausedException>(() => bot.CreateAsync(input, Token));
        foreach (var request in new MessagingControl[]
        {
            new(MessagingCommand.New, "replacement"), new(MessagingCommand.Title, "changed"),
            new(MessagingCommand.Branch), new(MessagingCommand.Resume, session), new(MessagingCommand.Undo),
            new(MessagingCommand.Retry), new(MessagingCommand.Compress), new(MessagingCommand.Model, "reset"),
            new(MessagingCommand.Personality, "concise")
        })
        {
            var result = await bot.ControlAsync(session, input, request, Token);
            Assert.Equal(new MessagingControlResult(MessagingHost.PausedReply), result);
        }
        foreach (var report in new MessagingControl[]
        {
            new(MessagingCommand.Context), new(MessagingCommand.Insights), new(MessagingCommand.Model, "list"),
            new(MessagingCommand.Personality), new(MessagingCommand.Compress, "--preview")
        })
        {
            var result = await bot.ControlAsync(session, input, report, Token);
            Assert.NotEqual(MessagingHost.PausedReply, result.Reply);
            Assert.DoesNotContain("private investigation", result.Reply);
            Assert.Null(result.SessionId);
        }
        Assert.Equal(1, (await bot.UsageAsync(session, input, Token)).Requests);
        Assert.True(_host.Pause.IsPaused);
        Assert.Equal("private investigation", _host.Pause.Read().Reason);
        Assert.Single(store.List());
        Assert.Equal(history, store.Messages(session));
        Assert.Single(_provider.Requests);
        Assert.True(_host.Pause.Resume(global));
        Assert.Equal("Done", await bot.RespondAsync(session, input with { Text = "explicit follow-up" }, Token));
        Assert.Equal(["existing question", "Done", "explicit follow-up"],
            _provider.Requests.Last().Messages.Skip(1).Select(item => item.Content));
    }

    [Fact]
    public async Task MessagingPauseDuringRetryResolutionLeavesTheOriginalConversationUntouched()
    {
        var input = Incoming("first prompt");
        var bot = BotWithModels(() => MessagingAliases);
        var choice = await bot.ControlAsync(null, input, new(MessagingCommand.Model, "fast"), Token);
        Assert.NotNull(choice.Model);
        input = input with { Model = choice.Model };
        string session = await bot.CreateAsync(input, Token);
        await bot.RespondAsync(session, input, Token);
        using var store = MessagingStore(input);
        var history = store.Messages(session);
        var retrying = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider, read: _ =>
        {
            _host.Pause.Engage("private investigation");
            return MessagingAliases;
        }, isPaused: () => _host.Pause.IsPaused);
        var retry = await retrying.ControlAsync(session, input, new(MessagingCommand.Retry), Token);
        Assert.Equal(new MessagingControlResult(MessagingHost.PausedReply), retry);
        Assert.True(_host.Pause.IsPaused);
        Assert.Equal(session, Assert.Single(store.List()).Id);
        Assert.Equal(history, store.Messages(session));
        Assert.Equal(["first prompt", "Done"], history.Where(m => m.Role != "system").Select(m => m.Content));
        Assert.Single(_provider.Requests);
    }

    [Fact]
    public async Task MessagingPauseAllowsAStartedReplyToCommitWithoutDispatchingAnotherTurn()
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider,
            isPaused: () => _host.Pause.IsPaused);
        var input = Incoming("active");
        string session = await bot.CreateAsync(input, Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Respond = async (_, token) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            return new ChatMessage("assistant", "already admitted");
        };
        var running = bot.RespondAsync(session, input, Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            _host.Pause.Engage("private business reason");
        }
        finally { finish.TrySetResult(); }
        Assert.Equal("already admitted", await running);
        var retry = await bot.ControlAsync(session, input, new(MessagingCommand.Retry), Token);
        Assert.Equal(MessagingHost.PausedReply, retry.Reply);
        Assert.Null(retry.SessionId);
        using var store = MessagingStore(input);
        Assert.Single(store.List());
        var history = store.Messages(session);
        Assert.Equal(["system", "user", "assistant"], history.Select(m => m.Role));
        Assert.Equal(["active", "already admitted"], history.Skip(1).Select(m => m.Content));
        Assert.Single(_provider.Requests);
    }
}
