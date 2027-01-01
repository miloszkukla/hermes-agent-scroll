using Hermes.Context;
using Hermes.Core;
using Hermes.Messaging;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private static IncomingMessage Incoming(string text) =>
        new("slack", "workspace/bot", "alice", "general", "thread", Guid.NewGuid().ToString("N"), text, false, true);

    private SessionStore MessagingStore(IncomingMessage route)
    {
        var child = new Profile(Path.Combine(_profile.Home, "messaging"), route.ScopeId);
        return new SessionStore(child.SessionsPath, child.Name);
    }

    [Fact]
    public async Task MessagingPersonalityUsesOnlyPresetsWithoutExposingLocalInstructionsOrEnablingTools()
    {
        _profile.SaveIdentity("private owner identity", null);
        File.WriteAllText(Path.Combine(_workspace, "AGENTS.md"), "private project notes");
        var bot = new MessagingConversations(_profile.Home, _host.Settings with
        {
            Instructions = "private owner instructions", Access = AccessMode.Ask, Workspace = _workspace, AutoReview = true
        }, _ => _provider);
        var input = Incoming("Please explain");
        var styles = await bot.ControlAsync(null, input, new(MessagingCommand.Personality), Token);
        Assert.Contains("none", styles.Reply);
        Assert.Contains("concise", styles.Reply);
        var invalid = await bot.ControlAsync(null, input, new(MessagingCommand.Personality, "private text"), Token);
        Assert.Null(invalid.Personality);
        Assert.DoesNotContain("private text", invalid.Reply);
        var style = await bot.ControlAsync(null, input, new(MessagingCommand.Personality, "concise"), Token);
        Assert.Empty(_provider.Requests);
        Assert.Equal("concise", style.Personality);
        input = input with { Personality = style.Personality };
        string session = await bot.CreateAsync(input, Token);
        await bot.RespondAsync(session, input, Token);
        var first = Assert.Single(_provider.Requests);
        Assert.Empty(first.Tools);
        Assert.Contains(Personalities.Description("concise"), first.Messages[0].Content);
        Assert.DoesNotContain("private", first.Messages[0].Content, StringComparison.OrdinalIgnoreCase);
        var clear = await bot.ControlAsync(session, input, new(MessagingCommand.Personality, "none"), Token);
        Assert.Equal("none", clear.Personality);
        await bot.RespondAsync(session, input with { Personality = clear.Personality }, Token);
        Assert.DoesNotContain(Personalities.Description("concise"), _provider.Requests.Last().Messages[0].Content);
        using var store = MessagingStore(input);
        Assert.Null(store.Get(session)!.Workspace);
        Assert.DoesNotContain(Personalities.Description("concise"), store.Messages(session)[0].Content);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task MessagingRetryForksExactlyTheLastPromptAndUndoClampsAtTheFirstUserTurn()
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider);
        var input = Incoming("first prompt") with { Personality = "teacher" };
        string source = await bot.CreateAsync(input, Token);
        await bot.RespondAsync(source, input, Token);
        await bot.RespondAsync(source, input with { Text = "second prompt" }, Token);
        using var store = MessagingStore(input);
        var before = store.Messages(source);
        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "replacement answer"));
        var result = await bot.ControlAsync(source, input with { Text = "/retry" }, new(MessagingCommand.Retry), Token);
        Assert.Equal("replacement answer", result.Reply);
        Assert.NotNull(result.SessionId);
        Assert.Equal(source, store.Get(result.SessionId)!.ParentId);
        Assert.Equal(before, store.Messages(source));
        Assert.Equal("replacement answer", store.Messages(result.SessionId)[^1].Content);
        var replay = _provider.Requests.Last();
        Assert.Empty(replay.Tools);
        Assert.Contains(Personalities.Description("teacher"), replay.Messages[0].Content);
        Assert.Equal(["first prompt", "Done", "second prompt"], replay.Messages.Skip(1).Select(m => m.Content));
        Assert.Equal(2, (await bot.UsageAsync(source, input, Token)).Requests);
        Assert.Equal(1, (await bot.UsageAsync(result.SessionId, input, Token)).Requests);
        var undo = await bot.ControlAsync(result.SessionId, input, new(MessagingCommand.Undo), Token);
        Assert.NotNull(undo.SessionId);
        Assert.Equal(["first prompt", "Done"], store.Messages(undo.SessionId).Skip(1).Select(m => m.Content));
        var empty = await bot.ControlAsync(result.SessionId, input, new(MessagingCommand.Undo, "999"), Token);
        Assert.NotNull(empty.SessionId);
        Assert.Equal("system", Assert.Single(store.Messages(empty.SessionId)).Role);
        Assert.Contains("2 turns", empty.Reply);
        Assert.Null((await bot.ControlAsync(empty.SessionId, input, new(MessagingCommand.Retry), Token)).SessionId);
        Assert.Null((await bot.ControlAsync(null, input, new(MessagingCommand.Undo), Token)).SessionId);
        Assert.Equal(3, _provider.Requests.Count);
    }

    [Fact]
    public async Task MessagingContextUsesTheActiveProjectionAndNeverEchoesContentOrProviderDetails()
    {
        var settings = _host.Settings with { ContextWindow = 16_384, OutputTokens = 2_048, Model = "private-model" };
        var bot = new MessagingConversations(_profile.Home, settings, _ => _provider);
        var input = Incoming("secret subject") with { Personality = "technical" };
        string session = await bot.CreateAsync(input, Token);
        using var store = MessagingStore(input);
        var rows = store.AppendBatch(session, [new("system", "secret instruction"), new("user", new string('a', 1000)),
            new("assistant", "secret reply"), new("user", "secret question"), new("assistant", "last answer")]);
        store.Compact(session, rows[2].Sequence, new("user", "secret summary"), rows[0].Sequence);
        var policy = new CompactionPolicy(settings.ContextWindow, settings.OutputTokens);
        var report = await bot.ControlAsync(session, input, new(MessagingCommand.Context, "all"), Token);
        Assert.Contains("16,384", report.Reply);
        Assert.Contains("2,048", report.Reply);
        Assert.Contains(FormattableString.Invariant($"{policy.Threshold:N0}"), report.Reply);
        Assert.Contains("Active messages · 4", report.Reply);
        Assert.Contains("Original messages · 5", report.Reply);
        Assert.Contains("Instructions", report.Reply);
        Assert.Contains("Assistant", report.Reply);
        Assert.Contains("User", report.Reply);
        Assert.DoesNotContain("secret", report.Reply);
        Assert.DoesNotContain("private-model", report.Reply);
        Assert.DoesNotContain(session, report.Reply);
        Assert.Null(report.SessionId);
        var plain = await bot.ControlAsync(session, input, new(MessagingCommand.Context), Token);
        Assert.DoesNotContain("Instructions", plain.Reply);
        Assert.Empty(_provider.Requests);
        Assert.Single(store.List());
    }

    [Fact]
    public async Task MessagingControlRejectsOtherRoutesAndNontextRetriesWithoutStartingATurn()
    {
        var bot = new MessagingConversations(_profile.Home, _host.Settings, _ => _provider);
        var input = Incoming("private content");
        string source = await bot.CreateAsync(input, Token);
        using var store = MessagingStore(input);
        store.Append(source, new("user", "private prompt", Attachments: [new("note", "text/plain", "aGk=")]));
        foreach (var other in new[] { input with { SenderId = "bob" }, input with { BotId = "other" },
            input with { ThreadId = "elsewhere" }, input with { ChatId = "other" } })
        {
            foreach (var command in new[] { MessagingCommand.Undo, MessagingCommand.Retry, MessagingCommand.Context })
            {
                var response = await bot.ControlAsync(source, other, new(command), Token);
                Assert.Contains("No active conversation", response.Reply);
                Assert.Null(response.SessionId);
            }
        }
        var media = await bot.ControlAsync(source, input, new(MessagingCommand.Retry), Token);
        Assert.Contains("cannot be retried", media.Reply);
        Assert.DoesNotContain("private prompt", media.Reply);
        Assert.Null(media.SessionId);
        Assert.Null((await bot.ControlAsync(source, input, new(MessagingCommand.Undo, "-3"), Token)).SessionId);
        Assert.Single(store.List());
        Assert.Empty(_provider.Requests);
    }
}
