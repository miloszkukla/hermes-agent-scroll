using Hermes.Messaging;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task MessagingNamedChatsForkAndResumeTheOriginalWithoutSendingControlTextToTheModel()
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider);
        var input = Incoming("/title Week 1");
        var named = await bot.ControlAsync(null, input, new(MessagingCommand.Title, "Week 1"), Token);
        string original = Assert.IsType<string>(named.SessionId);
        Assert.Null(named.Model);
        using var store = MessagingStore(input);
        Assert.Equal("Week 1", store.Get(original)!.Title);
        var empty = await bot.ControlAsync(original, input, new(MessagingCommand.Branch), Token);
        Assert.Null(empty.SessionId);
        Assert.Empty(_provider.Requests);
        await bot.RespondAsync(original, input with { Text = "First question" }, Token);
        var saved = store.Messages(original);
        var branch = await bot.ControlAsync(original, input, new(MessagingCommand.Branch, "Compare choices"), Token);
        string child = Assert.IsType<string>(branch.SessionId);
        Assert.Equal(original, store.Get(child)!.ParentId);
        Assert.Equal("Compare choices", store.Get(child)!.Title);
        Assert.Equal(saved.Select(row => row.Content), store.Messages(child).Select(row => row.Content));
        Assert.Equal(0, (await bot.UsageAsync(child, input, Token)).Requests);
        await bot.RespondAsync(child, input with { Text = "Alternate option" }, Token);
        Assert.Equal(saved, store.Messages(original));
        var reset = await bot.ControlAsync(child, input, new(MessagingCommand.New, "Next week"), Token);
        Assert.Equal(MessagingModelSelection.Reset, reset.Model);
        Assert.Equal("Next week", store.Get(reset.SessionId!)!.Title);
        Assert.Empty(store.Messages(reset.SessionId!));

        var reopened = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider);
        var resumed = await reopened.ControlAsync(reset.SessionId, input, new(MessagingCommand.Resume, original), Token);
        Assert.Equal(original, resumed.SessionId);
        Assert.DoesNotContain("First question", resumed.Reply);
        var rename = await reopened.ControlAsync(original, input, new(MessagingCommand.Title, "Earlier decisions"), Token);
        Assert.Equal(original, rename.SessionId);
        Assert.Equal("Earlier decisions", store.Get(original)!.Title);
        Assert.Equal(2, _provider.Requests.Count);
        await reopened.RespondAsync(original, input with { Text = "Follow-up" }, Token);
        var request = _provider.Requests.Last();
        Assert.Equal(["First question", "Done", "Follow-up"], request.Messages.Skip(1).Select(m => m.Content));
        Assert.Empty(request.Tools);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task MessagingDoesNotResumeOtherProfilesOwnerChatsOrWorkspaceHistories()
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider);
        var input = Incoming("/resume");
        var id = await bot.CreateAsync(input, Token);
        using var store = MessagingStore(input);
        foreach (var other in new[]
        {
            input with { SenderId = "bob" }, input with { ThreadId = "another" },
            input with { ChatId = "elsewhere" }, input with { BotId = "different" },
            input with { Platform = "discord" }
        })
        {
            var answer = await bot.ControlAsync(null, other, new(MessagingCommand.Resume, id), Token);
            Assert.Null(answer.SessionId);
            Assert.DoesNotContain(id, answer.Reply);
        }
        var archived = store.Create("private archive");
        store.Archive(archived.Id, true);
        foreach (var other in new[]
        {
            archived, store.Create("private tools", _workspace), store.Create("private api", apiManaged: true),
            _host.CreateChat("private owner")
        })
        {
            var answer = await bot.ControlAsync(id, input, new(MessagingCommand.Resume, other.Id), Token);
            Assert.Null(answer.SessionId);
            Assert.DoesNotContain("private", answer.Reply);
            Assert.DoesNotContain(other.Id, answer.Reply);
        }
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task MessagingConversationNamesCannotCreateAnInvalidBranchOrRevealAutomaticPromptTitles()
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider);
        var input = Incoming("confidential phrase");
        string id = await bot.CreateAsync(input, Token);
        await bot.RespondAsync(id, input, Token);
        using var store = MessagingStore(input);
        foreach (var command in new[] { MessagingCommand.New, MessagingCommand.Branch, MessagingCommand.Title })
        {
            var answer = await bot.ControlAsync(id, input, new(command, "bad\nname"), Token);
            Assert.Null(answer.SessionId);
            Assert.DoesNotContain("bad", answer.Reply);
        }
        Assert.Single(store.List());
        var branch = await bot.ControlAsync(id, input, new(MessagingCommand.Branch), Token);
        Assert.NotNull(branch.SessionId);
        Assert.DoesNotContain("confidential", branch.Reply);
        Assert.DoesNotContain("confidential", store.Get(branch.SessionId)!.Title);
        Assert.Single(_provider.Requests);
    }
}
