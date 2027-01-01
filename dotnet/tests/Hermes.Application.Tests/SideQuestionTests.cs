using System.Net;
using System.Text;
using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.LocalModels;
using Hermes.Portal;
using Hermes.Portal.Tests;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task SideQuestionDuringAnActiveParentHasOnlyRedactedDialogueAndDoesNotMutateTheTurn()
    {
        const string key = "selected+\"key<&value>";
        _host.Configure(_host.Settings with { Fallbacks = new(Spare()) }, key);
        var chat = _host.CreateChat(workspace: _workspace, model: "parent-model");
        _host.Store.AppendBatch(chat.Id,
        [
            new("system", "Private instructions"),
            new("user", "First " + key, Attachments: [new("Private file", "text/plain", "cHJpdmF0ZQ==")]),
            new("assistant", "Checking", [new("call", "read_file", """{"path":"private-item"}""")], Reasoning: "Private reasoning"),
            new("tool", "Private tool result", ToolCallId: "call", ToolName: "read_file"),
            new("assistant", "Stopped early", IsError: true),
            new("assistant", "Earlier finding")
        ]);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        var active = Signal();
        var release = Signal();
        _provider.Respond = async (rows, token) =>
        {
            if (rows[^1].Content == "Parent is running")
            {
                active.SetResult();
                await release.Task.WaitAsync(token);
                return new("assistant", "Parent reply");
            }
            return new("assistant", "Side reply " + key, Reasoning: "Side reasoning");
        };
        var parent = _host.SendAsync(chat.Id, "Parent is running", cancellationToken: lifetime.Token);
        await active.Task.WaitAsync(lifetime.Token);
        var prefix = _host.Store.Messages(chat.Id);
        var before = _host.Store.Get(chat.Id)!;
        try
        {
            Assert.True(_host.ChatInUse(chat.Id));
            var answer = await _host.AskSideQuestionAsync(chat.Id, "Summarize quickly " + key, lifetime.Token);
            Assert.Equal("Side reply ***", answer);
            Assert.False(parent.IsCompleted);
            Assert.True(_host.ChatInUse(chat.Id));
            var request = _provider.Requests.Last();
            Assert.Empty(request.Tools);
            Assert.Equal(["system", "user"], request.Messages.Select(row => row.Role));
            var input = string.Join('\n', request.Messages.Select(row => row.Content));
            Assert.Contains("First ***", input);
            Assert.Contains("Earlier finding", input);
            Assert.Contains("Parent is running", input);
            Assert.Contains("Summarize quickly ***", input);
            Assert.DoesNotContain("Private", input);
            Assert.DoesNotContain("private-item", input);
            Assert.DoesNotContain("Stopped early", input);
            Assert.DoesNotContain("cHJpdmF0ZQ==", input);
            Assert.DoesNotContain(key, input);
            Assert.Equal("parent-model", _routes.Last().Model);
            Assert.False(_routes.Last().AllowRequestRetries);
            Assert.Equal(2048, _routes.Last().MaxOutputTokens);
            Assert.Equal(JsonSerializer.Serialize(prefix), JsonSerializer.Serialize(_host.Store.Messages(chat.Id)));
            Assert.Equal(before with { InputTokens = 15, OutputTokens = 5 }, _host.Store.Get(chat.Id));
            Assert.Equal(1, _host.Store.Usage().Requests);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("Parent reply", (await parent).Content);
        Assert.Equal(2, _host.Store.Usage().Requests);
        Assert.DoesNotContain("Side reply", _host.Store.ExportJson(chat.Id));
        Assert.DoesNotContain("Summarize quickly", _host.Store.ExportJson(chat.Id));
    }

    [Fact]
    public async Task SideQuestionFreezesCurrentRouteModelKeyAndCommittedRowsAtAdmission()
    {
        _host.ConfigureTemporary(_host.Settings with { OutputTokens = 650 }, "original-key");
        var chat = _host.CreateChat(model: "stored");
        _host.Store.Append(chat.Id, new("user", "Original prompt"));
        var side = _host.AskSideQuestionAsync(chat.Id, "Which?", Token, "approved-override");
        _host.Store.Append(chat.Id, new("assistant", "Later reply"));
        _host.ConfigureTemporary(_host.Settings with { BaseUrl = "https://other.invalid/v1" }, "replacement-key");
        Assert.Equal("Done", await side);
        var selected = Assert.Single(_routes);
        Assert.Equal("approved-override", selected.Model);
        Assert.Equal("original-key", selected.ApiKey);
        Assert.Equal(650, selected.MaxOutputTokens);
        Assert.DoesNotContain("other.invalid", selected.BaseUrl);
        var rows = Assert.Single(_provider.Requests).Messages;
        Assert.Contains("Original prompt", rows[^1].Content);
        Assert.DoesNotContain("Later reply", rows[^1].Content);
        Assert.Equal("stored", _host.Store.Get(chat.Id)!.Model);
        Assert.Equal("approved-override", Assert.Single(_host.Store.Usage().Models).Model);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.AskSideQuestionAsync(chat.Id, "No", Token));
        Assert.Single(_routes);
    }

    [Fact]
    public async Task SideQuestionScopeAndParentModelAreCheckedBeforeDispatch()
    {
        var privateChat = _host.CreateChat();
        var unknown = _host.Store.Create(model: "imported");
        var api = _host.Store.Create(model: "stale", workspace: _workspace, apiManaged: true);
        _host.ArchiveChat(privateChat.Id, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.AskSideQuestionAsync(privateChat.Id, "Why?", Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.AskSideQuestionAsync(unknown.Id, "Why?", Token));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _host.AskSideQuestionAsync(api.Id, "Why?", Token));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _host.AskApiSideQuestionAsync(privateChat.Id, null, "Why?", Token));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _host.AskApiSideQuestionAsync(api.Id, null, "Why?", Token));
        Assert.Empty(_routes);
        Assert.Equal("Done", await _host.AskApiSideQuestionAsync(api.Id, _workspace, "A fresh question", Token));
        Assert.Equal("local", Assert.Single(_routes).Model);
        Assert.Empty(_host.Store.Messages(api.Id));
        Assert.Equal(1, _host.Store.Usage().Requests);
        Assert.Equal(15, _host.Store.Get(api.Id)!.InputTokens);
    }

    [Fact]
    public async Task SideQuestionNeverReroutesLocalGgufIncludingAReopenedBranch()
    {
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs();
        await using var live = await _host.StartLocalModelAsync(model, engine, Allow, token: Token);
        Assert.NotNull(live);
        var id = live.SessionId;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.AskSideQuestionAsync(id, "Who?", Token));
        await live.DisposeAsync();
        using var reopened = new AgentHost(_profile, options => { _routes.Enqueue(options); return _provider; });
        var branch = reopened.Store.Branch(id);
        foreach (var chat in new[] { id, branch.Id })
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.AskSideQuestionAsync(chat, "Who?", Token, "cloud"));
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task SideQuestionSkipsOldestRowsAndRedactsBeforeClippingTheLatest()
    {
        const string key = "secret-over-a-length-boundary";
        _host.Configure(_host.Settings, key);
        var chat = _host.CreateChat();
        for (int i = 0; i < 20; i++)
            _host.Store.Append(chat.Id, new(i % 2 == 0 ? "user" : "assistant", $"row-{i:D2} " + new string('x', 1990)));
        _host.Store.Append(chat.Id, new("user", "Latest " + new string('q', 1988) + key + "🔎 End"));
        await _host.AskSideQuestionAsync(chat.Id, "What happened?", Token);
        var prompt = Assert.Single(_provider.Requests).Messages[^1].Content;
        Assert.Contains("Earlier or long messages omitted", prompt);
        Assert.DoesNotContain("row-00", prompt);
        Assert.Contains("row-19", prompt);
        Assert.Contains("Latest", prompt);
        Assert.DoesNotContain("secre", prompt);
        Assert.DoesNotContain('\uFFFD', prompt);
        Assert.DoesNotContain("End", prompt);
        Assert.InRange(prompt.Length, 20000, 24100);
    }

    [Fact]
    public async Task SideQuestionKeepsTheModelReserveForSmallMultilingualContexts()
    {
        _host.Configure(_host.Settings with { ContextWindow = 4096, OutputTokens = 2048 });
        var chat = _host.CreateChat();
        for (int i = 0; i < 25; i++) _host.Store.Append(chat.Id, new("user", i + " " + new string('界', 300)));
        await _host.AskSideQuestionAsync(chat.Id, "Last?", Token);
        var request = Assert.Single(_provider.Requests);
        Assert.Contains("USER: 24 ", request.Messages[^1].Content);
        Assert.DoesNotContain("USER: 0 ", request.Messages[^1].Content);
        Assert.InRange(ContextCompressor.EstimateTokens(request.Messages), 100, 2048);
        await Assert.ThrowsAsync<ArgumentException>(() => _host.AskSideQuestionAsync(chat.Id, new string('界', 2200), Token));
        Assert.Single(_routes);
    }

    [Fact]
    public async Task SideQuestionKeepsTheNewestMultilingualRowWhenItExceedsTheWindowOnItsOwn()
    {
        _host.Configure(_host.Settings with { ContextWindow = 4096, OutputTokens = 2048 });
        var chat = _host.CreateChat();
        _host.Store.Append(chat.Id, new("user", "Earlier text"));
        _host.Store.Append(chat.Id, new("assistant", "Latest " + new string('界', 2300)));
        await _host.AskSideQuestionAsync(chat.Id, "Where?", Token);
        var prompt = Assert.Single(_provider.Requests).Messages;
        Assert.Contains("ASSISTANT: Latest ", prompt[^1].Content);
        Assert.DoesNotContain("Earlier text", prompt[^1].Content);
        Assert.InRange(ContextCompressor.EstimateTokens(prompt), 1700, 2048);
    }

    [Fact]
    public async Task SideQuestionRejectsInvalidInputPauseAndCancellationBeforeProviderCreation()
    {
        var chat = _host.CreateChat(workspace: _workspace);
        foreach (var question in new[]
        {
            " ", "@file:notes.md", "review @folder:docs", "hidden\u202e", "\u001b[0m", "\ud800",
            new string('x', 4001), new string('界', 2731)
        })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => _host.AskSideQuestionAsync(chat.Id, question, Token));
        _host.Pause.Engage("Private note");
        var paused = await Assert.ThrowsAsync<DispatchPausedException>(() => _host.AskSideQuestionAsync(chat.Id, "Why?", Token));
        Assert.DoesNotContain("Private note", paused.ToString());
        Assert.True(_host.Pause.Resume());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.AskSideQuestionAsync(chat.Id, "Why?", stop.Token));
        Assert.Empty(_routes);
        Assert.Empty(_host.Store.Messages(chat.Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task SideQuestionUsesPortalExactlyOnceEvenWhenTheServiceRequestsAReplay(HttpStatusCode status)
    {
        var inference = new Handler((_, _, _) =>
        {
            var response = Fixture.Error("stream_options is an unsupported parameter", status);
            response.Headers.TryAddWithoutValidation("Retry-After", "0");
            return Task.FromResult(response);
        });
        var auth = Fixture.Login();
        var portal = new NousPortal(auth, inference);
        using var host = new AgentHost(new Profile(_root.FullName, "signed"), portal: portal);
        host.Configure(host.Settings with { BaseUrl = NousPortal.InferenceBaseUrl, Model = "offline" });
        await portal.SignInAsync(_ => { }, Token);
        var chat = host.CreateChat();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.AskSideQuestionAsync(chat.Id, "Why?", Token));
        Fixture.Safe(failure);
        Assert.Single(inference.Requests);
        Assert.Equal(2, auth.Requests.Count);
        Assert.Empty(host.Store.Messages(chat.Id));
    }
}
