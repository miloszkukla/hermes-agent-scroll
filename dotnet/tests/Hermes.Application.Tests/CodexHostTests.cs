using Hermes.Codex;
using Hermes.Core;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task CodexSendsOnlyFreshInputAndWritesAnOrdinaryRouteBoundTranscript()
    {
        var existing = _host.CreateChat("Other owner", _workspace);
        _host.Store.Append(existing.Id, new("user", "Leave this elsewhere"));
        var before = File.ReadAllBytes(_profile.SettingsPath);
        var link = new FakeCodex();
        using var host = CodexHost(link);
        await using var chat = await OpenCodexChat(host);
        Assert.True(chat.IsRunning);
        Assert.True(_host.ChatInUse(chat.SessionId));
        Assert.Null(host.Store.Get(chat.SessionId)!.Workspace);
        Assert.True(host.ReviewProvider(chat.SessionId).NeedsConfirmation);
        Assert.Throws<IOException>(() => _host.DeleteChat(chat.SessionId));
        Assert.Throws<IOException>(() => _host.ChooseChatModel(_host.ReviewProvider(chat.SessionId), "local", true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.CodexAccountAsync(
            TestCodexPath, CodexOperation.Logout, AcceptCodex, token: Token));
        Assert.Equal(1, link.Launches);
        List<string> events = [];
        var callbacks = new TurnCallbacks(row => events.Add(row.Role), events.Add, Usage: usage => events.Add($"usage {usage.OutputTokens}"));
        string question = "Which part of @file:inert.md is literal?";
        Assert.Equal("Verified answer", (await chat.SendAsync(question, callbacks, Token)).Content);
        Assert.Equal(["user", "Verified answer", "usage 6", "assistant"], events);
        await chat.SendAsync("Next", token: Token);
        Assert.Equal([question, "Next"], link.Prompts);
        Assert.Equal(1, link.Calls.Count(method => method == "thread/start"));
        Assert.Equal(2, link.Calls.Count(method => method == "turn/start"));
        Assert.Equal([question, "Verified answer", "Next", "Verified answer"], host.Store.Messages(chat.SessionId).Select(m => m.Content));
        Assert.Equal(22, host.Store.Get(chat.SessionId)!.InputTokens);
        var counts = Assert.Single(host.Store.Usage().Models);
        Assert.Equal("codex-app-server/demo-model", counts.Model);
        Assert.Equal(new TokenUsage(22, 12, 6), counts.Totals);
        string export = host.Store.ExportJson(chat.SessionId);
        foreach (var hidden in new[] { TestCodexPath, link.User!, link.Account, "example@example.invalid", "Leave this elsewhere", "test-thread" })
            Assert.DoesNotContain(hidden, export);
        Assert.Equal(before, File.ReadAllBytes(_profile.SettingsPath));
        await chat.DisposeAsync();
        Assert.False(chat.IsRunning);
        Assert.False(_host.ChatInUse(chat.SessionId));
        Assert.True(_host.ReviewProvider(chat.SessionId).NeedsConfirmation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(chat.SessionId, "No automatic restart", cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => chat.SendAsync("No retry", token: Token));
        Assert.Equal(1, link.Disposals);
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData(CodexOperation.Chat)]
    [InlineData(CodexOperation.Login)]
    [InlineData(CodexOperation.Logout)]
    [InlineData(CodexOperation.Status)]
    public async Task CodexDeclineDoesNotStartAnyProcessOrSession(CodexOperation operation)
    {
        var link = new FakeCodex();
        using var host = CodexHost(link);
        var count = host.Store.List().Count;
        int reviews = 0;
        Task<bool> No(ApprovalRequest request, CancellationToken _)
        {
            reviews++;
            Assert.Contains(operation.ToString(), request.Details);
            return Task.FromResult(false);
        }
        if (operation == CodexOperation.Chat)
            Assert.Null(await host.StartCodexAsync(TestCodexPath, "demo-model", No, Token));
        else
            Assert.Null(await host.CodexAccountAsync(TestCodexPath, operation, No,
                operation == CodexOperation.Login ? (_, _) => throw new InvalidOperationException() : null, Token));
        Assert.Equal(1, reviews);
        Assert.Equal(0, link.Launches);
        Assert.Equal(count, host.Store.List().Count);
        Assert.Empty(link.Calls);
    }

    [Fact]
    public async Task CodexAccountDoesNotOpenAChatOrWriteAChallengeToHistory()
    {
        var link = new FakeCodex { User = null };
        using var host = CodexHost(link);
        CodexDeviceCode? seen = null;
        var result = await host.CodexAccountAsync(TestCodexPath, CodexOperation.Login, AcceptCodex, (code, _) =>
        {
            Assert.Equal("ABCD-1234", code.UserCode);
            Assert.Equal("https://auth.openai.com/codex/device", code.VerificationUrl);
            Assert.DoesNotContain(code.UserCode, code.ToString());
            seen = code;
            return Task.CompletedTask;
        }, Token);
        Assert.NotNull(seen);
        Assert.Empty(seen.UserCode);
        Assert.Equal(new CodexStatus(true), result);
        Assert.DoesNotContain("thread/start", link.Calls);
        Assert.Equal(1, link.Disposals);
        Assert.Empty(host.Store.List());
        Assert.Empty(_provider.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" cloud")]
    [InlineData("model --tools")]
    [InlineData("https://api.example.invalid")]
    [InlineData("a/b")]
    [InlineData("m\u202Eodel")]
    [InlineData("sk-credential")]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz")]
    public async Task CodexModelMustBeAnExplicitNonSensitiveIdBeforeReview(string model)
    {
        var link = new FakeCodex();
        using var host = CodexHost(link);
        Assert.False(host.ValidCodexModel(model));
        await Assert.ThrowsAsync<ArgumentException>(() => host.StartCodexAsync(TestCodexPath, model, AcceptCodex, Token));
        Assert.Equal(0, link.Reviews);
        Assert.Equal(0, link.Launches);
    }

    [Theory]
    [InlineData("signed-out")]
    [InlineData("wrong-workspace")]
    [InlineData("other-account")]
    [InlineData("no-isolation")]
    [InlineData("lost-state")]
    public async Task CodexRequiresStableIdentityAndIsolationBeforeCreatingLocalHistory(string change)
    {
        var link = new FakeCodex();
        if (change == "signed-out") link.User = null;
        if (change == "no-isolation") link.Isolated = false;
        link.OnThread = () =>
        {
            if (change == "wrong-workspace") link.Account = "other-workspace";
            if (change == "other-account") link.User = "other-user";
            if (change == "lost-state") link.Lost = true;
        };
        using var host = CodexHost(link);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => OpenCodexChat(host));
        Assert.Empty(host.Store.List());
        Assert.Empty(link.Prompts);
        Assert.Equal(1, link.Disposals);
    }
}
