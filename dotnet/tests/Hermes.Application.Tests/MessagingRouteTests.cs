using Hermes.Core;
using Hermes.Messaging;
using Hermes.Storage;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string MessagingAliases = """
        [{"profile":"default","alias":"fast","model":"Vendor/Small:v1"},
         {"profile":"other","alias":"foreign","model":"PrivateModel"}]
        """;

    private MessagingConversations BotWithModels(Func<string?> configuration) =>
        new(_profile.Home, _host.Settings, options =>
        {
            _routes.Enqueue(options);
            return _provider;
        }, _ => configuration());

    [Fact]
    public async Task MessagingOnlyUsesApprovedAliasesOnTheOriginalProviderAndRecordsActualUsage()
    {
        string? config = null;
        var bot = BotWithModels(() => config);
        var input = Incoming("/model");
        var disabled = await bot.ControlAsync(null, input, new(MessagingCommand.Model), Token);
        Assert.Contains("disabled", disabled.Reply);
        Assert.DoesNotContain(_host.Settings.Model, disabled.Reply);
        config = MessagingAliases;
        var list = await bot.ControlAsync(null, input, new(MessagingCommand.Model, "list"), Token);
        Assert.Contains("fast", list.Reply);
        Assert.DoesNotContain("Vendor", list.Reply);
        Assert.DoesNotContain("foreign", list.Reply);
        Assert.DoesNotContain(_host.Settings.BaseUrl, list.Reply);
        foreach (var name in new[] { "foreign", "unlisted", "Vendor/Small:v1", "../model" })
        {
            var denied = await bot.ControlAsync(null, input, new(MessagingCommand.Model, name), Token);
            Assert.Null(denied.Model);
            Assert.DoesNotContain(name, denied.Reply);
        }

        var choose = await bot.ControlAsync(null, input, new(MessagingCommand.Model, "fast"), Token);
        Assert.NotNull(choose.Model);
        Assert.DoesNotContain("Vendor", choose.Reply);
        Assert.Empty(_routes);
        input = input with { Model = choose.Model, Text = "Please answer" };
        var id = await bot.CreateAsync(input, Token);
        Assert.Equal("Done", await bot.RespondAsync(id, input, Token));
        var retry = await bot.ControlAsync(id, input, new(MessagingCommand.Retry), Token);
        Assert.NotNull(retry.SessionId);
        Assert.Equal(2, _routes.Count);
        Assert.All(_routes, options =>
        {
            Assert.Equal("Vendor/Small:v1", options.Model);
            Assert.Equal(_host.Settings.BaseUrl, options.BaseUrl);
            Assert.Equal(_host.Settings.Protocol, options.Kind);
        });
        Assert.All(_provider.Requests, request => Assert.Empty(request.Tools));
        using var store = MessagingStore(input);
        Assert.Equal(new ModelUsage("Vendor/Small:v1", new(30, 10), 2), Assert.Single(store.Usage().Models));
        var reset = await bot.ControlAsync(id, input, new(MessagingCommand.Model, "reset"), Token);
        Assert.Equal(MessagingModelSelection.Reset, reset.Model);
        await bot.RespondAsync(id, input with { Model = null }, Token);
        Assert.Equal(_host.Settings.Model, _routes.Last().Model);
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task MessagingRefusesRemovedRemappedOrReboundModelsBeforeAnyChargeOrBranch()
    {
        string? config = MessagingAliases;
        var bot = BotWithModels(() => config);
        var input = Incoming("Question");
        var choose = await bot.ControlAsync(null, input, new(MessagingCommand.Model, "fast"), Token);
        input = input with { Model = choose.Model };
        string id = await bot.CreateAsync(input, Token);
        using var store = MessagingStore(input);
        store.Append(id, new("user", "Question"));
        foreach (var update in new string?[] { null, "[]", MessagingAliases.Replace("Small", "Large") })
        {
            config = update;
            Assert.Contains("/model reset", await bot.RespondAsync(id, input, Token));
            foreach (var action in new[] { MessagingCommand.Retry, MessagingCommand.Compress })
            {
                var response = await bot.ControlAsync(id, input, new(action), Token);
                Assert.Contains("/model reset", response.Reply);
                Assert.Null(response.SessionId);
            }
            var status = await bot.ControlAsync(id, input, new(MessagingCommand.Model), Token);
            Assert.Contains("/model reset", status.Reply);
        }
        var moved = new MessagingConversations(_profile.Home, _host.Settings with { BaseUrl = "https://new.example.test/v1" },
            _ => _provider, _ => MessagingAliases);
        Assert.Contains("/model reset", await moved.RespondAsync(id, input, Token));
        Assert.Single(store.List());
        Assert.Single(store.Messages(id));
        Assert.Equal(0, store.Usage().Requests);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task MessagingInsightsContainsOnlyNumericActivityOnThisRouteAcrossItsConversations()
    {
        var bot = BotWithModels(() => null);
        var input = Incoming("/insights");
        string active = await bot.CreateAsync(input, Token);
        using var store = MessagingStore(input);
        string previous = store.Create("private subject").Id;
        store.Append(active, new("user", "private prompt"));
        store.Append(active, new("assistant", "private answer", [new("id", "private_tool", "{}")]));
        store.AddUsage(active, 10, 4, "private-model", 3);
        store.Append(previous, new("user", "private earlier", Timestamp: DateTimeOffset.UtcNow.AddDays(-4)));
        store.AddUsage(previous, 20, 7, "another-private-model", 2, DateTimeOffset.UtcNow.AddDays(-4));
        store.Archive(previous, true);
        var foreign = input with { ThreadId = "other" };
        using var other = MessagingStore(foreign);
        string sibling = other.Create("foreign route").Id;
        other.AddUsage(sibling, 999, 999, "foreign-model");
        _host.Store.AddUsage(_host.Store.Create("owner profile").Id, 888, 888);
        var result = await bot.ControlAsync(active, input, new(MessagingCommand.Insights), Token);
        Assert.Contains("Conversations · 2", result.Reply);
        Assert.Contains("Input tokens · 30", result.Reply);
        Assert.Contains("Output tokens · 11", result.Reply);
        Assert.Contains("Cached input · 5", result.Reply);
        Assert.Contains("Active days · 2", result.Reply);
        Assert.Contains("User messages · 2", result.Reply);
        Assert.Contains("Assistant messages · 1", result.Reply);
        foreach (string marker in new[] { "private", "foreign", "888", "999", active, previous, sibling })
            Assert.DoesNotContain(marker, result.Reply);
        var today = await bot.ControlAsync(active, input, new(MessagingCommand.Insights, "--days 1"), Token);
        Assert.Contains("Conversations · 1", today.Reply);
        Assert.Contains("Input tokens · 10", today.Reply);
        var denied = await bot.ControlAsync(active, foreign, new(MessagingCommand.Insights), Token);
        Assert.Contains("No active conversation", denied.Reply);
        Assert.Empty(_provider.Requests);
        Assert.Equal(2, store.Messages(active).Count);
    }

    private static void SeedForMessagingCompression(SessionStore store, string id)
    {
        var transcript = new List<ChatMessage> { new("system", "Private policy") };
        for (int i = 0; i < 16; i++)
        {
            transcript.Add(new("user", $"User {i} " + new string('u', 800)));
            transcript.Add(new("assistant", $"Answer {i} " + new string('a', 800)));
        }
        store.AppendBatch(id, transcript);
    }

    [Fact]
    public async Task MessagingCompressionPreviewsLocallyThenChargesTheSelectedModelAndPreservesTheFullTranscript()
    {
        var bot = BotWithModels(() => MessagingAliases);
        var input = Incoming("/compress");
        var chosen = await bot.ControlAsync(null, input, new(MessagingCommand.Model, "fast"), Token);
        input = input with { Model = chosen.Model };
        string id = await bot.CreateAsync(input, Token);
        using var store = MessagingStore(input);
        SeedForMessagingCompression(store, id);
        var original = store.Messages(id);
        var preview = await bot.ControlAsync(id, input, new(MessagingCommand.Compress, "here 3 --preview"), Token);
        Assert.Contains("Local preview", preview.Reply);
        Assert.DoesNotContain("Private policy", preview.Reply);
        Assert.Empty(_provider.Requests);
        Assert.Equal(0, store.Usage().Requests);
        Assert.Equal(original, store.ActiveMessages(id));

        _provider.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "private checkpoint text"));
        var result = await bot.ControlAsync(id, input, new(MessagingCommand.Compress, "here 3"), Token);
        Assert.Contains("Full history retained", result.Reply);
        Assert.DoesNotContain("private", result.Reply);
        Assert.Null(result.SessionId);
        Assert.Equal("Vendor/Small:v1", Assert.Single(_routes).Model);
        var request = Assert.Single(_provider.Requests);
        Assert.Empty(request.Tools);
        var prompt = Assert.Single(request.Messages);
        Assert.DoesNotContain("Private policy", prompt.Content);
        Assert.DoesNotContain("User 13 ", prompt.Content);
        Assert.Contains("User 12 ", prompt.Content);
        var active = store.ActiveMessages(id);
        Assert.True(active.Count < original.Count);
        Assert.Contains(active, row => row.Content.Contains("private checkpoint text"));
        Assert.Equal(original.TakeLast(6), active.TakeLast(6));
        Assert.Equal(original, store.Messages(id));
        Assert.Equal(new ModelUsage("Vendor/Small:v1", new(15, 5), 1), Assert.Single(store.Usage().Models));
        Assert.Equal(1, (await bot.UsageAsync(id, input, Token)).Requests);
    }

    [Fact]
    public async Task MessagingCompressionHonorsCaseSensitiveFocusAndStopBeforePersistingAnyLateReply()
    {
        var bot = BotWithModels(() => null);
        var input = Incoming("/compact Keep ProjectA");
        string id = await bot.CreateAsync(input, Token);
        using var store = MessagingStore(input);
        SeedForMessagingCompression(store, id);
        var before = store.ActiveMessages(id);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _provider.Respond = async (_, _) =>
        {
            await stop.CancelAsync();
            return new("assistant", "late summary");
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bot.ControlAsync(id, input, new(MessagingCommand.Compress, "Keep ProjectA"), stop.Token));
        var request = Assert.Single(_provider.Requests);
        Assert.Contains("Keep ProjectA", Assert.Single(request.Messages).Content);
        Assert.Equal(before, store.ActiveMessages(id));
        Assert.Equal(1, store.Usage().Requests);
        Assert.Empty(request.Tools);
    }
}
