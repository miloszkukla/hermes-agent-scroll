using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed class ModelOptionsCommandTests
{
    [Theory]
    [InlineData("org/model:latest --session --reasoning high", "org/model:latest", "high")]
    [InlineData("--reasoning LOW --SESSION gpt-5.4", "gpt-5.4", "low")]
    [InlineData("MiXeD --session", "MiXeD", null)]
    public void SessionScopeAndEffortAreSeparateFromTheModel(string text, string name, string? effort)
    {
        var parsed = ModelOptionsCommand.Parse("/MODEL", text);
        Assert.True(parsed.Session);
        Assert.Equal(name, parsed.Model);
        Assert.Equal(effort, parsed.Effort);
        Assert.False(parsed.Reasoning);
        Assert.False(parsed.Status);
    }

    [Theory]
    [InlineData("/model", "name --provider fake")]
    [InlineData("/model", "name --once")]
    [InlineData("/model", "name --global")]
    [InlineData("/model", "--session --session name")]
    [InlineData("/model", "reset --session")]
    [InlineData("/model", "reset --reasoning none")]
    [InlineData("/model", "name --reasoning")]
    [InlineData("/model", "--reasoning xhigh")]
    [InlineData("/model", "--refresh")]
    [InlineData("/model", "name --reasoning medium --reasoning high")]
    [InlineData("/model", "name\n/model hidden")]
    [InlineData("/model", "name\u202e")]
    [InlineData("/model", "name other")]
    [InlineData("/model", "https://provider.invalid/private-value")]
    [InlineData("/model", "model?api_key=private-value")]
    [InlineData("/model", "../../private-value")]
    [InlineData("/model", "@file:private-value")]
    [InlineData("/reasoning", "hide")]
    [InlineData("/reasoning", "show")]
    [InlineData("/reasoning", "clamp")]
    [InlineData("/reasoning", "full")]
    [InlineData("/reasoning", "low --global")]
    [InlineData("/reasoning", "max --once")]
    [InlineData("/reasoning", "persistent")]
    [InlineData("/reasoning", "ultra")]
    [InlineData("/reasoning", "20")]
    [InlineData("/reasoning", "low high")]
    [InlineData("/other", "private-value")]
    public void UnsupportedArgumentsNeverBecomePartOfTheId(string command, string value)
    {
        var error = Assert.Throws<ArgumentException>(() => ModelOptionsCommand.Parse(command, value));
        Assert.DoesNotContain("private-value", error.Message);
    }

    [Theory]
    [InlineData(ProviderKind.ChatCompletions, "fixture.invalid", "plain", "high", "reasoning_effort = high")]
    [InlineData(ProviderKind.Responses, "fixture.invalid", "plain", "none", "reasoning.effort = none")]
    [InlineData(ProviderKind.ChatCompletions, "api.deepseek.com", "deepseek-flash", "xhigh", "reasoning_effort = max")]
    [InlineData(ProviderKind.ChatCompletions, "api.deepseek.com", "deepseek-v3", "medium", null)]
    [InlineData(ProviderKind.ChatCompletions, "api.groq.com", "plain", "high", null)]
    [InlineData(ProviderKind.ChatCompletions, "api.groq.com", "plain", "none", "reasoning_effort = none")]
    [InlineData(ProviderKind.ChatCompletions, "openrouter.ai", "anthropic/claude-4.6", "high", null)]
    [InlineData(ProviderKind.ChatCompletions, "openrouter.ai", "other/model", "medium", "reasoning.effort = medium")]
    [InlineData(ProviderKind.Anthropic, "fixture.invalid", "claude-4.6", "xhigh", "output_config.effort = max")]
    [InlineData(ProviderKind.Anthropic, "fixture.invalid", "claude-haiku-4-5", "high", null)]
    [InlineData(ProviderKind.Anthropic, "fixture.invalid", "claude-3-opus", "high", "thinking budget = 3072 tokens")]
    [InlineData(ProviderKind.Anthropic, "fixture.invalid", "claude-3-opus", "none", null)]
    [InlineData(ProviderKind.Responses, "api.openai.com", "gpt-6-astra", "none", null)]
    [InlineData(ProviderKind.Responses, "api.openai.com", "gpt-5.4", "max", null)]
    [InlineData(ProviderKind.ChatCompletions, "api.openai.com", "gpt-4o", "high", null)]
    public void WirePreviewOnlyOffersEffortFieldsThatWouldActuallyBeEmitted(
        ProviderKind kind, string host, string model, string level, string? expected)
    {
        var provider = new ProviderOptions(kind, "https://" + host + "/v1", model, "fixture-only", 4096, level);
        Assert.Equal(expected, ProviderReasoning.Describe(provider));
    }
}

public sealed partial class AgentHostTests
{
    private static ModelOptionsCommand Effort(string value = "high") => ModelOptionsCommand.Parse("/reasoning", value);

    [Fact]
    public async Task ModelOptionsHonorOneReviewedDestinationWithoutChangingProfileOrOtherChats()
    {
        const string key = "session-synthetic-private-key";
        _host.ConfigureTemporary(_host.Settings with { Effort = "low" }, key);
        var before = File.ReadAllText(_profile.SettingsPath);
        var chat = _host.CreateInteractiveChat(workspace: _workspace);
        var other = _host.CreateInteractiveChat(workspace: _workspace);
        var change = ModelOptionsCommand.Parse("/model", "Org/Model --reasoning medium --session");
        var review = _host.ReviewModelOptions(chat.Id, chat.Model, chat.Workspace, change);
        Assert.True(review.NeedsConfirmation);
        Assert.Contains("reasoning_effort = medium", review.Details);
        Assert.Contains("Org/Model", review.Details);
        Assert.Contains("localhost", review.Details);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(review));
        Assert.Empty(_routes);
        var applied = _host.ConfirmModelOptions(review, confirmed: true);
        Assert.Throws<InvalidOperationException>(() => _host.ConfirmModelOptions(review, true));
        Assert.Equal(chat.Id, applied.Reasoning?.SessionId);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(applied.Reasoning));
        Assert.Equal("Org/Model", _host.Store.Get(chat.Id)!.Model);
        Assert.Equal("local", _host.Store.Get(other.Id)!.Model);
        var callback = new TurnCallbacks(Approve: Allow) { Reasoning = applied.Reasoning };
        await _host.SendAsync(chat.Id, "One", callback, cancellationToken: Token);
        await _host.SendAsync(chat.Id, "Two", callback, cancellationToken: Token);
        Assert.Equal(2, _routes.Count(route => route.ReasoningEffort == "medium"));
        Assert.All(_routes.Where(route => route.ReasoningEffort == "medium"), route =>
        {
            Assert.Equal("Org/Model", route.Model);
            Assert.False(route.AllowRequestRetries);
            Assert.NotNull(route.BeforeRequestAsync);
        });
        Assert.Equal(2, _host.Store.Usage().Requests);
        await _host.SendAsync(chat.Id, "Ordinary", cancellationToken: Token);
        Assert.Equal("low", _routes.Last().ReasoningEffort);
        Assert.Equal(before, File.ReadAllText(_profile.SettingsPath));
        Assert.DoesNotContain("reasoning_effort", JsonSerializer.Serialize(_host.Store.Messages(chat.Id)));
    }

    [Fact]
    public async Task ModelOptionsNewSelectionBindsOnlyToTheExactFreshComposer()
    {
        var review = _host.ReviewModelOptions(null, "local", _workspace, Effort("none --session"));
        var selection = _host.ConfirmModelOptions(review, true).Reasoning!;
        Assert.Null(selection.SessionId);
        var callbacks = new TurnCallbacks(Approve: Allow) { Reasoning = selection };
        var unrelated = _host.CreateInteractiveChat(workspace: _workspace);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(unrelated.Id, "No", callbacks, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => _host.CreateInteractiveChat(reasoning: selection));
        var exact = _host.CreateInteractiveChat(workspace: _workspace, reasoning: selection);
        Assert.Equal(exact.Id, selection.SessionId);
        Assert.Throws<InvalidOperationException>(() => _host.CreateInteractiveChat(workspace: _workspace, reasoning: selection));
        Assert.Empty(_routes);
        await _host.SendAsync(exact.Id, "Accepted", callbacks, cancellationToken: Token);
        Assert.Equal("none", _routes.Last().ReasoningEffort);
    }

    [Theory]
    [InlineData("route")]
    [InlineData("queue")]
    [InlineData("rates")]
    [InlineData("key")]
    [InlineData("owner")]
    [InlineData("settings")]
    [InlineData("pause")]
    [InlineData("reversal")]
    [InlineData("queue-reversal")]
    [InlineData("declined")]
    public void ModelOptionsRejectStaleOrReplayedReview(string change)
    {
        var id = _host.CreateInteractiveChat().Id;
        using var second = new AgentHost(_profile, _ => _provider);
        var command = ModelOptionsCommand.Parse("/model", "new --reasoning high");
        var review = _host.ReviewModelOptions(id, "local", null, command);
        var owner = _host;
        switch (change)
        {
            case "route" or "reversal":
                second.ChooseChatModel(second.ReviewProvider(id), "different");
                if (change == "reversal") second.ChooseChatModel(second.ReviewProvider(id), "local");
                break;
            case "queue" or "queue-reversal":
                var queued = second.Store.EnqueueInput(id, "held", []);
                if (change == "queue-reversal") second.Store.RemoveQueuedInput(id, queued.Id);
                break;
            case "key": _host.ConfigureTemporary(_host.Settings, "synthetic-rotated"); break;
            case "settings": second.Configure(second.Settings with { OutputTokens = 3000 }); break;
            case "rates": File.WriteAllText(UsagePricing.FilePath(_profile), """{"models":{"new":{"output":12}}}"""); break;
            case "pause": _host.Pause.Engage(); break;
            case "owner": owner = second; break;
        }
        Assert.ThrowsAny<InvalidOperationException>(() => owner.ConfirmModelOptions(review, change != "declined"));
        Assert.NotEqual("new", _host.Store.Get(id)!.Model);
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("key")]
    [InlineData("queued")]
    [InlineData("remote")]
    [InlineData("override")]
    [InlineData("model")]
    [InlineData("unattended")]
    [InlineData("files")]
    [InlineData("slash")]
    [InlineData("unapproved")]
    [InlineData("speed")]
    public async Task ModelOptionsRefuseWrongPrincipalAndIndirectInputsBeforeCommit(string change)
    {
        _host.Configure(FastOptions);
        var chat = _host.CreateInteractiveChat();
        string id = chat.Id;
        var selection = _host.ConfirmModelOptions(_host.ReviewModelOptions(id, chat.Model, null, Effort()), true).Reasoning;
        var callbacks = new TurnCallbacks(Approve: change == "unapproved" ? null : Allow) { Reasoning = selection };
        if (change == "other") id = _host.CreateChat().Id;
        if (change == "key") _host.ConfigureTemporary(_host.Settings, "rotated");
        if (change == "queued") _host.Store.EnqueueInput(id, "held", []);
        if (change == "model")
        {
            using var second = new AgentHost(_profile);
            second.ChooseChatModel(second.ReviewProvider(id), "different");
        }
        if (change == "speed")
            callbacks = callbacks with { Fast = _host.ConfirmFastMode(_host.ReviewFastMode(id, chat.Model, FastMode.Fast)) };
        string input = change == "files" ? "@file:private" : change == "slash" ? "/retry" : "private";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(id, input, callbacks, cancellationToken: Token,
            unattended: change == "unattended", workspaceOnly: change == "remote", modelOverride: change == "override" ? "other" : null));
        Assert.Empty(_host.Store.Messages(id));
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
        if (change == "queued") Assert.Equal("held", Assert.Single(_host.Store.QueuedInputs(id)).Text);
    }

    [Fact]
    public async Task ModelOptionsRecheckCredentialsAfterCommitBeforeAProviderRequest()
    {
        using var handler = new ModelOptionsHandler();
        using var http = new HttpClient(handler);
        using var host = new AgentHost(new Profile(_root.FullName, "rotating"), p => new HttpChatProvider(http, p));
        host.Configure(FastOptions, "original-placeholder");
        var chat = host.CreateInteractiveChat();
        var choice = host.ConfirmModelOptions(host.ReviewModelOptions(chat.Id, chat.Model, null, Effort()), true);
        var callbacks = new TurnCallbacks(Approve: Allow, Committed: row =>
        {
            if (row.Role == "user") host.ConfigureTemporary(host.Settings, "changed-placeholder");
        }) { Reasoning = choice.Reasoning };
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SendAsync(chat.Id, "first", callbacks, cancellationToken: Token));
        Assert.Empty(handler.Requests);
        Assert.Single(host.Store.Messages(chat.Id), row => row.Role == "user");
        Assert.DoesNotContain(host.Store.Messages(chat.Id), row => row.Role == "assistant");
    }

    [Fact]
    public void ModelOptionsRequireDestinationConfirmationAndShowOnlyPublicRouteInformation()
    {
        var chat = _host.CreateInteractiveChat();
        _host.Store.Append(chat.Id, new("user", "private history"));
        _host.Configure(_host.Settings with { BaseUrl = "https://new.invalid/v1", Model = "other" }, "synthetic-private");
        var change = ModelOptionsCommand.Parse("/model", "other");
        var review = _host.ReviewModelOptions(chat.Id, "local", null, change);
        Assert.True(review.NeedsConfirmation);
        Assert.Contains("Previous provider   http://localhost:11434", review.Details);
        Assert.Contains("https://new.invalid/v1/chat/completions", review.Details);
        Assert.DoesNotContain("private history", review.Details);
        Assert.DoesNotContain("synthetic-private", JsonSerializer.Serialize(review));
        Assert.Throws<InvalidOperationException>(() => _host.ConfirmModelOptions(review));
        Assert.True(_host.ReviewProvider(chat.Id).NeedsConfirmation);
        Assert.Throws<InvalidOperationException>(() => _host.ReviewModelOptions(chat.Id, "local", null, Effort()));
        var reviewed = _host.ReviewModelOptions(chat.Id, "local", null, change);
        _host.ConfirmModelOptions(reviewed, true);
        Assert.False(_host.ReviewProvider(chat.Id).NeedsConfirmation);
        Assert.Empty(_routes);
    }

    [Fact]
    public void ModelOptionsRequireApprovalForPricierModelsAndRefuseUnsupportedEffort()
    {
        File.WriteAllText(UsagePricing.FilePath(_profile), """{"models":{"local":{"output":1},"other":{"output":7}}}""");
        var chat = _host.CreateChat();
        var request = ModelOptionsCommand.Parse("/model", "other");
        var review = _host.ReviewModelOptions(chat.Id, "local", null, request);
        Assert.True(review.NeedsConfirmation);
        Assert.Contains("output 7", review.Details);
        Assert.Throws<InvalidOperationException>(() => _host.ConfirmModelOptions(review));
        Assert.Equal("local", _host.Store.Get(chat.Id)!.Model);
        _host.ConfigureTemporary(_host.Settings with { Protocol = ProviderKind.Anthropic });
        Assert.Throws<InvalidOperationException>(() => _host.ReviewModelOptions(null, "local", null,
            ModelOptionsCommand.Parse("/model", "claude-haiku-4-5 --reasoning medium")));
        Assert.Empty(_routes);
    }

    private sealed class ModelOptionsHandler : HttpMessageHandler
    {
        public readonly List<JsonElement> Requests = [];
        public bool Reject;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var json = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Requests.Add(json);
            if (Reject) return new(HttpStatusCode.ServiceUnavailable);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = "Visible answer." }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 13, completion_tokens = 5, total_tokens = 18 }
                })
            };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ModelOptionsPhysicalRequestUsesReviewedEffortAndCannotRetryOrFallback(bool reject)
    {
        using var handler = new ModelOptionsHandler { Reject = reject };
        using var http = new HttpClient(handler);
        using var host = new AgentHost(new Profile(_root.FullName, "private"), p => new HttpChatProvider(http, p));
        host.Configure(FastOptions);
        var chat = host.CreateInteractiveChat();
        var selection = host.ConfirmModelOptions(host.ReviewModelOptions(chat.Id, chat.Model, null, Effort("medium")), true);
        int approvals = 0;
        var callbacks = new TurnCallbacks(Approve: (_, _) => { approvals++; return Task.FromResult(true); })
            { Reasoning = selection.Reasoning, OfferFallbacks = true };
        var run = host.SendAsync(chat.Id, "private", callbacks, cancellationToken: Token);
        if (reject) await Assert.ThrowsAsync<HttpRequestException>(() => run);
        else Assert.Equal("Visible answer.", (await run).Content);
        Assert.Equal(0, approvals);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("medium", request.GetProperty("reasoning_effort").GetString());
        Assert.False(request.TryGetProperty("service_tier", out _));
    }
}
